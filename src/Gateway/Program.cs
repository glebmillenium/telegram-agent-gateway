using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace TelegramGateway;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is not ["--config", var file])
        {
            Console.Error.WriteLine("Usage: Gateway --config <file.json>");
            return 2;
        }
        try
        {
            var config = GatewayConfig.Load(file);
            await using var app = GatewayApp.Build(config);
            await app.RunAsync();
            return 0;
        }
        catch (Exception error)
        {
            // Configuration and upstream exceptions may carry paths, auth values or Telegram request URLs.
            Console.Error.WriteLine($"Gateway startup or shutdown failed ({error.GetType().Name}). Check configuration, state directory and port.");
            return 1;
        }
    }
}

// Workers may only start side effects after Kestrel has successfully acquired the configured port.
public sealed class GatewayListener
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void Open() => ready.TrySetResult();
    internal Task WaitAsync(CancellationToken token) => ready.Task.WaitAsync(token);
}

public static class GatewayApp
{
    public static WebApplication Build(GatewayConfig config, Action<IServiceCollection>? configure = null)
    {
        config.Validate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, config.Port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            server.Limits.MaxRequestBodySize = 65536;
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton<GatewayListener>();
        builder.Services.AddSingleton<GatewayStore>();
        builder.Services.AddSingleton<ILoggerProvider>(services =>
        {
            _ = services.GetRequiredService<GatewayStore>();
            return new GatewayFileLogger(config);
        });
        builder.Services.AddSingleton(_ => RouteHttp.CreateClient());
        builder.Services.AddKeyedSingleton<HttpClient>("webhook", (_, _) => RouteHttp.CreateWebhookClient());
        builder.Services.AddSingleton<TelegramTransport>();
        builder.Services.AddSingleton<ICodexRunner, ToolFreeCodexRunner>();
        builder.Services.AddSingleton<IRouteAdapter, SlackAdapter>();
        builder.Services.AddSingleton<IRouteAdapter>(provider => new WebhookAdapter(provider.GetRequiredKeyedService<HttpClient>("webhook")));
        builder.Services.AddSingleton<IRouteAdapter, CodexAdapter>();
        builder.Services.AddSingleton<LocalReplyClient>();
        builder.Services.AddSingleton<ReplyService>();
        builder.Services.AddHostedService<TelegramPoller>();
        builder.Services.AddHostedService<RouteWorker>();
        builder.Services.AddHostedService<ReplyWorker>();
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.Lifetime.ApplicationStarted.Register(app.Services.GetRequiredService<GatewayListener>().Open);
        app.Use(async (context, next) =>
        {
            // Browser pages cannot drive the local service. Adapters send JSON with explicit bearer auth.
            if (context.Request.Headers.ContainsKey("Origin") || context.Request.Host.Host != "127.0.0.1" && context.Request.Host.Host != "localhost")
            { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            await next(context);
        });
        app.MapGet("/health", (GatewayStore store) => Results.Json(store.Summary()));
        app.MapPost("/mcp", (HttpContext http, GatewayStore store, ReplyService replies) => Call(http, config, store, replies, true));
        app.MapPost("/local/reply", (HttpContext http, GatewayStore store, ReplyService replies) => Call(http, config, store, replies, false));
        app.MapPost("/local/reply-status", (HttpContext http, GatewayStore store, ReplyService replies) => Call(http, config, store, replies, false));
        return app;
    }

    private static (BotConfig Bot, ReplySource Source) Identify(HttpContext http, GatewayConfig config)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length is < 23 or > 8200)
            throw new ApiError("unauthorized", 401);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(header[7..]));
        foreach (var bot in config.Bots)
        foreach (var source in bot.ReplySources)
        {
            var secret = Environment.GetEnvironmentVariable(source.TokenEnv);
            if (string.IsNullOrEmpty(secret) || !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(Encoding.UTF8.GetBytes(secret)))) continue;
            return (bot, source);
        }
        throw new ApiError("unauthorized", 401);
    }

    private static IResult Rpc(JsonNode? id, JsonObject content, bool error = false) => Results.Json(new
    {
        jsonrpc = "2.0", id, result = new
        {
            isError = error, structuredContent = content, content = new[] { new { type = "text", text = content.ToJsonString() } }
        }
    });

    private static string Required(JsonObject input, string name) =>
        input[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw new ApiError("invalid_arguments");

    private static async Task<IResult> Call(HttpContext http, GatewayConfig config, GatewayStore store, ReplyService replies, bool rpc)
    {
        JsonNode? id = null;
        try
        {
            var (bot, source) = Identify(http, config);
            if (!http.Request.HasJsonContentType()) throw new ApiError("expected_json", 415);
            var body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject
                ?? throw new ApiError("invalid_request");
            var input = body;
            var send = http.Request.Path == "/local/reply";
            if (rpc)
            {
                id = body["id"];
                if (id is not JsonValue || (string?)body["jsonrpc"] != "2.0" || (string?)body["method"] != "tools/call" ||
                    body["params"] is not JsonObject parameters || parameters["arguments"] is not JsonObject args)
                    throw new ApiError("invalid_rpc");
                input = args;
                send = Required(parameters, "name") switch
                {
                    "reply_to_slack_event" or "reply_to_routed_event" => true,
                    "get_slack_event_status" or "get_routed_event_status" => false,
                    "ping" or "status" => false,
                    _ => throw new ApiError("unsupported_tool")
                };
                if ((string?)parameters["name"] is "ping" or "status")
                    return Rpc(id, new JsonObject { ["status"]="ok", ["bot_reference"]=TelegramIngress.Name(bot) });
            }
            string eventField = rpc ? "event_id" : "eventId";
            if (input.Any(p => p.Key != eventField && (!send || p.Key is not ("text" or "reply_id"))))
                throw new ApiError("invalid_arguments");
            var eventId = Required(input, eventField);
            JsonObject result;
            if (send)
            {
                var replyId = input.ContainsKey("reply_id") ? Required(input, "reply_id") : null;
                // A disconnected client must not cancel a Telegram send that this process has already claimed.
                var lifetime = http.RequestServices.GetRequiredService<IHostApplicationLifetime>();
                result = await replies.SubmitAsync(bot, source, eventId, Required(input, "text"), replyId, lifetime.ApplicationStopping);
            }
            else
            {
                replies.Authorize(bot, eventId);
                result = store.Status(eventId, bot);
            }
            return rpc ? Rpc(id, result) : Results.Json(result);
        }
        catch (ApiError e)
        {
            var error = new JsonObject { ["error"] = e.Message };
            return rpc && id != null && e.Status != 401 ? Rpc(id, error, true) : Results.Json(error, statusCode: e.Status);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException)
        { return Results.BadRequest(); }
    }
}
