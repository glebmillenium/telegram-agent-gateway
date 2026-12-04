using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

public interface IRouteAdapter
{
    string Type { get; }
    Task<RouteResult> DeliverAsync(DeliveryContext context, CancellationToken ct);
}

public sealed record RouteResult(JsonObject Receipt, string? ReplyText = null);

public sealed class RouteDeliveryException(string outcome, string code, TimeSpan? retryAfter = null) : Exception(code)
{
    public string Outcome { get; } = outcome;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal static class RouteOptions
{
    internal static void ValidateDefinition(RouteConfig route)
    {
        var options = route.Options;
        string[] keys = route.Type switch
        {
            "slack" => ["channel", "app_id", "bot_id", "token_env"],
            "webhook" => ["url", "url_env", "bearer_env", "authorization_env", "accept_status"],
            "codex" => ["executable", "reply_token_env"],
            _ => throw new InvalidDataException("Unknown route type")
        };
        if (options == null) throw new InvalidDataException("Missing route options");
        foreach (var (key, value) in options)
        {
            if (key is "timeout_seconds" or "max_attempts" or "retry_seconds")
            {
                if (value is not JsonValue setting || !setting.TryGetValue<int>(out _))
                    throw new InvalidDataException("Invalid route retry/timeout");
            }
            else if (!keys.Contains(key, StringComparer.Ordinal) || value is not JsonValue field ||
                     !field.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) ||
                     key.EndsWith("_env", StringComparison.Ordinal) && !GatewayConfig.ValidEnv(text))
                throw new InvalidDataException("Invalid route option: " + route.Id);
        }
        if (keys.Any(key => key is not ("reply_token_env" or "bearer_env" or "authorization_env" or "url" or "url_env" or "accept_status") && !options.ContainsKey(key)))
            throw new InvalidDataException("Missing route option: " + route.Id);
        if (route.Type == "slack" && (!Regex.IsMatch((string)options["channel"]!, @"\A[CG][A-Z0-9]{4,39}\z") ||
            !Regex.IsMatch((string)options["app_id"]!, @"\AA[A-Z0-9]{4,39}\z") ||
            !Regex.IsMatch((string)options["bot_id"]!, @"\AB[A-Z0-9]{4,39}\z")))
            throw new InvalidDataException("Invalid Slack identity");
        if (route.Type == "webhook")
        {
            if (options.ContainsKey("bearer_env") == options.ContainsKey("authorization_env"))
                throw new InvalidDataException("Webhook requires exactly one credential reference");
            if (options.ContainsKey("url") == options.ContainsKey("url_env"))
                throw new InvalidDataException("Webhook requires exactly one destination reference");
            if (options.ContainsKey("accept_status") && (string?)options["accept_status"] != "200")
                throw new InvalidDataException("Only a strict HTTP 200 acknowledgement is supported");
            try { _ = WebhookDestination(options); }
            catch (RouteDeliveryException e) { throw new InvalidDataException(e.Message); }
        }
        if (route.Type == "codex" && !ToolFreeCodexRunner.IsExecutablePath((string)options["executable"]!))
            throw new InvalidDataException("Invalid Codex executable path");
    }

    internal static Uri WebhookDestination(JsonObject options)
    {
        if (options.ContainsKey("url_env"))
        {
            var value = Environment.GetEnvironmentVariable(Required(options, "url_env"));
            if (string.IsNullOrWhiteSpace(value)) throw new RouteDeliveryException("rejected", "webhook_destination_unavailable");
            return RouteHttp.WebhookUri(value);
        }
        return RouteHttp.WebhookUri(Required(options, "url"));
    }

    internal static string Required(JsonObject options, string key)
    {
        if (options[key] is JsonValue node && node.TryGetValue<string>(out var value)
            && !string.IsNullOrWhiteSpace(value))
            return value;

        throw new RouteDeliveryException("rejected", $"route_invalid_{key}");
    }

    internal static AuthenticationHeaderValue Bearer(JsonObject options, string key)
    {
        var name = Required(options, key);
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(value) || value.Length > 4096 ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && !"-._~+/=".Contains(c)))
            throw new RouteDeliveryException("rejected", "route_credential_unavailable");

        return new AuthenticationHeaderValue("Bearer", value);
    }

    internal static void AuthorizeWebhook(HttpRequestHeaders headers, JsonObject options)
    {
        if (options.ContainsKey("bearer_env") == options.ContainsKey("authorization_env"))
            throw new RouteDeliveryException("rejected", "webhook_invalid_credentials");
        if (options.ContainsKey("bearer_env"))
        {
            headers.Authorization = Bearer(options, "bearer_env");
            return;
        }
        var value = Environment.GetEnvironmentVariable(Required(options, "authorization_env"));
        if (string.IsNullOrEmpty(value) || value.Length > 4096 || value != value.Trim() ||
            value.Any(c => c is < ' ' or > '~') || !headers.TryAddWithoutValidation("Authorization", value))
            throw new RouteDeliveryException("rejected", "route_credential_unavailable");
    }

    internal static TimeSpan RetryDelay(HttpResponseHeaders headers)
    {
        var value = headers.RetryAfter;
        var duration = value?.Delta ?? (value?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(1);
        return TimeSpan.FromSeconds(Math.Clamp(duration.TotalSeconds, 1, int.MaxValue));
    }

    internal static CancellationTokenSource Deadline(JsonObject options, int defaultSeconds, CancellationToken parent)
    {
        var seconds = defaultSeconds;
        if (options.TryGetPropertyValue("timeout_seconds", out var node) &&
            (node is not JsonValue value || !value.TryGetValue(out seconds) || seconds is < 1 or > 240))
            throw new RouteDeliveryException("rejected", "route_invalid_timeout_seconds");
        var source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        source.CancelAfter(TimeSpan.FromSeconds(seconds));
        return source;
    }

    internal static async Task<JsonObject> ReadJsonAsync(HttpContent content, int maximumBytes, CancellationToken ct)
    {
        // LoadIntoBufferAsync enforces the limit even with chunked transfer encoding.
        await content.LoadIntoBufferAsync(maximumBytes, ct);
        using var stream = await content.ReadAsStreamAsync(ct);
        return await JsonNode.ParseAsync(stream, cancellationToken: ct) as JsonObject
            ?? throw new System.Text.Json.JsonException("Invalid route response");
    }
}
