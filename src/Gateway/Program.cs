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
#if GATEWAY_DESKTOP
        if (args.Length == 0) return await GatewayTray.DesktopEntry.RunDefaultAsync();
        if (args is ["--minimized"]) return await GatewayTray.DesktopEntry.RunDefaultAsync(minimized: true);
        if (args is ["--config", var explicitConfig])
            return await GatewayTray.DesktopEntry.RunAsync(explicitConfig, minimized: false);
        if (args is ["desktop", "--config", var desktopConfig])
            return await GatewayTray.DesktopEntry.RunAsync(desktopConfig, minimized: false);
        if (args is ["desktop", "--config", var minimizedConfig, "--minimized"])
            return await GatewayTray.DesktopEntry.RunAsync(minimizedConfig, minimized: true);
        GatewayTray.DesktopConsole.AttachIfNeeded();
#endif
        if (args.Length != 0 && args[0] == "call")
            return await GatewayCli.RunAsync(args[1..]);
        if (args.Length != 0 && args[0] == "serve")
        {
            if (args is not ["serve", "--config", _])
            {
                Console.Error.WriteLine("Usage: Gateway serve --config <file.json>");
                return 2;
            }
            args = args[1..];
        }

        if (args is ["--import-outbound", var configFile, var botId, var sourceDatabase, var expectedOffset])
        {
            try
            {
                var migrationConfig = GatewayConfig.Load(configFile);
                var bot = migrationConfig.Bots.Single(b => b.Id == botId);
                if (!long.TryParse(expectedOffset, out var offset) || offset <= 0) throw new InvalidDataException("A verified initial offset is required.");
                using var legacy = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = Path.GetFullPath(sourceDatabase), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false
                }.ToString());
                legacy.Open();
                using var query = legacy.CreateCommand();
                query.CommandText = "SELECT value FROM gw_meta WHERE key='cursor'";
                if (!long.TryParse(query.ExecuteScalar()?.ToString(), out var previous) || previous != offset)
                    throw new InvalidDataException("Cursor does not match.");
                var scopes = TelegramIngress.Scopes(bot).OfType<JsonObject>().ToList();
                query.CommandText = "SELECT chat,topic,mid FROM gw_outbound_links ORDER BY chat,topic,mid";
                using var rows = query.ExecuteReader();
                var receipts = new List<(long Chat,long Topic,long Mid)>();
                while (rows.Read())
                {
                    var chat = rows.GetInt64(0); var topic = rows.GetInt64(1); var mid = rows.GetInt64(2);
                    if (mid > 0 && topic is -1 or > 0 && scopes.Any(scope => (long?)scope["chat_id"] == chat &&
                        ((bool?)scope["all_topics"] == true || ((long?)scope["topic_id"] ?? -1) == topic)))
                        receipts.Add((chat,topic,mid));
                }
                using var target = new GatewayStore(migrationConfig);
                Console.WriteLine(JsonSerializer.Serialize(new { bot = bot.Id, imported = target.AddVerifiedOutbound(bot.Id,receipts) }));
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Outbound receipt import failed ({error.GetType().Name}).");
                return 1;
            }
        }
        if (args is ["--migrate-reply-config", var oldConfig, var newConfig])
        {
            try
            {
                var count = ReplyConfigMigration.Run(GatewayConfig.Load(oldConfig, verifyRouteEnvironment: false), GatewayConfig.Load(newConfig, verifyRouteEnvironment: false));
                Console.WriteLine(JsonSerializer.Serialize(new { migrated = count }));
                return 0;
            }
            catch (Exception error)
            {
                var code = error is InvalidDataException ? error.Message : error.GetType().Name; Console.Error.WriteLine($"Reply configuration migration failed ({code}).");
                return 1;
            }
        }
        if (args is ["--verify-telegram", var probeFile])
        {
            try
            {
                var probeConfig = GatewayConfig.Load(probeFile);
                using var http = RouteHttp.CreateClient();
                var transport = new TelegramTransport(http);
                var results = await Task.WhenAll(probeConfig.Bots.Select(async bot =>
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                        await transport.VerifyConnectionAsync(bot, timeout.Token);
                        return new { bot = bot.Id, connected = true, category = "verified", code = (int?)null };
                    }
                    catch (TelegramRejectedException error)
                    {
                        return new { bot = bot.Id, connected = false, category = "telegram_rejected", code = error.Code };
                    }
                    catch (Exception error)
                    {
                        return new { bot = bot.Id, connected = false, category = error.GetType().Name, code = (int?)null };
                    }
                }));
                Console.WriteLine(JsonSerializer.Serialize(results));
                return results.Length > 0 && results.All(x => x.connected) ? 0 : 1;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Telegram verification failed ({error.GetType().Name}).");
                return 1;
            }
        }
        if (args is not ["--config", var file])
        {
            Console.Error.WriteLine("Usage: Gateway serve --config <file.json> | Gateway call <bot> <operation>");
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
        builder.Services.AddSingleton<StandingDraftService>();
        builder.Services.AddSingleton<AgentChannel>();
        builder.Services.AddSingleton<DocumentUploads>();
        builder.Services.AddSingleton<GroupMemberships>();
        builder.Services.AddHostedService(services => services.GetRequiredService<GroupMemberships>());
        builder.Services.AddHostedService<TelegramPoller>();
        builder.Services.AddHostedService<RouteWorker>();
        builder.Services.AddHostedService<ReplyWorker>();
        builder.Services.AddHostedService<DeliveryReactionWorker>();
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
        app.MapPost("/local/attachment", (HttpContext http, GatewayStore store, ReplyService replies) => Call(http, config, store, replies, false));
        app.MapPost("/local/document", (HttpContext http, DocumentUploads documents) => CallDocument(http, config, documents, true));
        app.MapPost("/local/document-status", (HttpContext http, DocumentUploads documents) => CallDocument(http, config, documents, false));
        app.MapPost("/local/visual-reply", (HttpContext http, DocumentUploads documents) => CallDocument(http, config, documents, true, visual:true));
        return app;
    }

    private static (BotConfig Bot, ReplySource Source) Identify(HttpContext http, GatewayConfig config)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length is < 23 or > 8200)
            throw new ApiError("unauthorized", 401);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(header[7..]));
        foreach (var bot in config.Bots)
        foreach (var source in bot.EffectiveReplySources)
        {
            var secret = Environment.GetEnvironmentVariable(source.TokenEnv);
            if (string.IsNullOrEmpty(secret) || !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(Encoding.UTF8.GetBytes(secret)))) continue;
            return (bot, source);
        }
        throw new ApiError("unauthorized", 401);
    }

    private static async Task<IResult> CallDocument(HttpContext http, GatewayConfig config, DocumentUploads documents, bool send, bool visual = false)
    {
        try
        {
            var (bot, source) = Identify(http, config);
            var stopping = http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            var result = send ? await documents.SendAsync(http,bot,source,stopping,visual) : await documents.StatusAsync(http,bot,source);
            return Results.Json(result);
        }
        catch (ApiError e) { return Results.Json(new { error=e.Message }, statusCode:e.Status); }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException e)
        {
            return Results.Json(new { error=e.StatusCode == 413 ? "document_too_large" : "invalid_document_request" }, statusCode:e.StatusCode);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
        { return Results.Json(new { error="invalid_document_request" }, statusCode:400); }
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
            if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly:false } limit)
                limit.MaxRequestBodySize = TelegramText.MaxJsonBytes;
            var body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject
                ?? throw new ApiError("invalid_request");
            if (http.Request.Path == "/local/attachment")
            {
                if (source.StandingChat is not null && source.WebhookRoute is null && !source.DirectReply && source.VerifiedSlackRoute is null)
                    throw new ApiError("unsupported_tool", 403);
                if (body.Count != 2 || body["index"] is not JsonValue v || !v.TryGetValue<int>(out var index) || index < 0)
                    throw new ApiError("invalid_arguments");
                var eventIdForFile = Required(body, "event_id");
                var captured = replies.Authorize(bot, eventIdForFile, source);
                if (source.VerifiedSlackRoute is { } slack && !store.IsRoutedEvent(eventIdForFile, slack))
                    throw new ApiError("event_unavailable", 404);
                if (captured.Envelope["data"]?["attachments"] is not JsonArray list || index >= list.Count ||
                    list[index] is not JsonObject attachment) throw new ApiError("attachment_unavailable", 404);
                var transport = http.RequestServices.GetRequiredService<TelegramTransport>();
                var bytes = await transport.DownloadAttachmentAsync(bot, Required(attachment, "file_id"), http.RequestAborted);
                return Results.Bytes(bytes, "application/octet-stream");
            }
            var input = body;
            var send = http.Request.Path == "/local/reply";
            if (rpc)
            {
                id = body["id"];
                if (id is not JsonValue || (string?)body["jsonrpc"] != "2.0" || (string?)body["method"] != "tools/call" ||
                    body["params"] is not JsonObject parameters || parameters["arguments"] is not JsonObject args)
                    throw new ApiError("invalid_rpc");
                input = args;
                var tool = Required(parameters, "name");
                if (tool is "send_agent_message" or "get_agent_inbox" or "reply_to_agent_event" or "get_agent_event_status")
                {
                    var peers = http.RequestServices.GetRequiredService<AgentChannel>();
                    return Rpc(id, await peers.CallAsync(bot, source, tool, input,
                        http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
                }
                if (tool is "send_message" or "create_draft" or "send_draft" or "get_draft_status")
                {
                    if (source.StandingChat is null) throw new ApiError("standing_send_unavailable", 403);
                    var service = http.RequestServices.GetRequiredService<StandingDraftService>();
                    return Rpc(id, await service.CallAsync(bot, source, tool, input,
                        http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
                }
                if (source.StandingChat is not null && source.WebhookRoute is null && !source.DirectReply && tool is not ("ping" or "status"))
                    throw new ApiError("unsupported_tool", 403);
                if (tool == "get_routed_event")
                {
                    if (source.WebhookRoute is null && !source.DirectReply) throw new ApiError("unsupported_tool", 403);
                    if (input.Count != 1) throw new ApiError("invalid_arguments");
                    var routedId = Required(input, "event_id");
                    var captured = replies.Authorize(bot, routedId, source);
                    var response = Rpc(id, store.PresentWithTopicName(captured.Envelope));
                    var returnedText = captured.Envelope["data"]?["text"] is JsonValue value &&
                        value.TryGetValue<string>(out var text) ? text : null;
                    store.RecordRoutedEventRead(routedId, source.Id, returnedText ?? "");
                    return response;
                }
                send = tool switch
                {
                    "reply_to_slack_event" or "reply_to_routed_event" => true,
                    "get_slack_event_status" or "get_routed_event_status" => false,
                    "ping" or "status" => false,
                    _ => throw new ApiError("unsupported_tool")
                };
                if ((string?)parameters["name"] is "ping" or "status")
                    return Rpc(id, new JsonObject { ["status"]="ok", ["bot_reference"]=TelegramIngress.Name(bot) });
            }
            if (source.StandingChat is not null && source.WebhookRoute is null && !source.DirectReply) throw new ApiError("unsupported_tool", 403);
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
                replies.Authorize(bot, eventId, source);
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
