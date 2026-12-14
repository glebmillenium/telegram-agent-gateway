using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

public sealed class SlackAdapter(HttpClient http) : IRouteAdapter
{
    public string Type => "slack";
    private static readonly Uri Api = new("https://slack.com/api/");
    private static readonly HashSet<string> Rejections =
    [
        "account_inactive", "channel_not_found", "invalid_auth", "is_archived", "missing_scope",
        "no_permission", "not_allowed_token_type", "not_in_channel", "restricted_action", "token_revoked",
        "invalid_arguments", "msg_too_long", "no_text", "invalid_blocks", "posting_to_general_channel_denied"
    ];

    public async Task<RouteResult> DeliverAsync(DeliveryContext context, CancellationToken ct)
    {
        var options = context.Route.Options;
        var channel = RouteOptions.Required(options, "channel");
        var bot = RouteOptions.Required(options, "bot_id");
        var app = RouteOptions.Required(options, "app_id");
        var token = RouteOptions.Bearer(options, "token_env");
        if (!Regex.IsMatch(token.Parameter!, @"\Axoxb-[A-Za-z0-9-]+\z"))
            throw new RouteDeliveryException("rejected", "slack_credential_unavailable");

        // Slack wakes the consumer; the authenticated local API serves the canonical event.
        if (context.Event["eventId"] is not JsonValue idNode || !idNode.TryGetValue<string>(out var eventId) ||
            eventId is null || !Regex.IsMatch(eventId, @"\Abot:[A-Za-z0-9_]{1,64}:tg--?[0-9]{1,20}--?[0-9]{1,20}-[0-9]{1,20}(?:-[ur][A-Za-z0-9]{1,64})?\z"))
            throw new RouteDeliveryException("rejected", "invalid_slack_event_id");
        var wireText = new JsonObject { ["eventId"] = eventId, ["type"] = "gateway.event.ref.v1" }.ToJsonString();
        using var deadline = RouteOptions.Deadline(options, 20, ct);
        var cancel = deadline.Token;
        var channelQuery = "channel=" + Uri.EscapeDataString(channel);
        var posting = false;
        var posted = false;
        try
        {
            var identity = await CallAsync("auth.test", token, null, cancel);
            if (identity["bot_id"]?.GetValue<string>() != bot)
                throw new RouteDeliveryException("rejected", "slack_bot_mismatch");
            var info = await CallAsync("conversations.info?" + channelQuery, token, null, cancel);
            if (info["channel"] is not JsonObject details || details["id"]?.GetValue<string>() != channel ||
                details["is_private"]?.GetValue<bool>() != true || details["is_member"]?.GetValue<bool>() == false ||
                new[] { "is_im", "is_mpim", "is_ext_shared", "is_archived" }.Any(k => details[k]?.GetValue<bool>() == true))
                throw new RouteDeliveryException("rejected", "slack_channel_not_private");
            await CallAsync("conversations.history?" + channelQuery + "&oldest=0.000001&latest=0.000002&limit=1", token, null, cancel);

            var post = new JsonObject
            {
                ["channel"] = channel, ["text"] = wireText, ["parse"] = "none",
                ["mrkdwn"] = false, ["link_names"] = false, ["unfurl_links"] = false, ["unfurl_media"] = false
            };
            posting = true;
            var result = await CallAsync("chat.postMessage", token, post, cancel);
            posted = true;
            var ts = result["ts"]?.GetValue<string>();
            if (result["channel"]?.GetValue<string>() != channel || ts is null || !Regex.IsMatch(ts, @"\A[0-9]{1,16}\.[0-9]{6}\z"))
                throw new RouteDeliveryException("unknown", "slack_invalid_receipt");
            var warnings = result["response_metadata"]?["warnings"];
            if (warnings is not null and not JsonArray || result["warning"]?.GetValue<string>() == "message_truncated" ||
                warnings is JsonArray items && items.Any(w => w?.GetValue<string>() == "message_truncated"))
                throw new RouteDeliveryException("unknown", "slack_invalid_or_truncated_receipt");

            var history = await CallAsync("conversations.history?" + channelQuery + "&latest=" + ts + "&inclusive=true&limit=1", token, null, cancel);
            if (history["messages"] is not JsonArray { Count: 1 } messages || messages[0] is not JsonObject msg)
                throw new RouteDeliveryException("unknown", "slack_read_pending");
            var profileApp = msg["bot_profile"]?["app_id"]?.GetValue<string>();
            if (msg["type"]?.GetValue<string>() != "message" || msg["ts"]?.GetValue<string>() != ts ||
                msg["bot_id"]?.GetValue<string>() != bot || (msg["app_id"]?.GetValue<string>() ?? profileApp) != app ||
                profileApp is not null && profileApp != app || (msg["channel"]?.GetValue<string>() ?? channel) != channel ||
                msg["edited"] is not null || (msg["thread_ts"]?.GetValue<string>() ?? ts) != ts ||
                msg["text"]?.GetValue<string>() != wireText)
                throw new RouteDeliveryException("unknown", "slack_readback_mismatch");
            return new RouteResult(new JsonObject { ["channel"] = channel, ["ts"] = ts, ["payload_kind"] = "gateway.event.ref.v1" });
        }
        catch (RouteDeliveryException failure) when (posted && failure.Outcome != "unknown")
        {
            // A readback failure can never authorize a second POST.
            throw new RouteDeliveryException("unknown", failure.Message);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new RouteDeliveryException(posting ? "unknown" : "retryable", "slack_transport_unconfirmed");
        }
    }

    private async Task<JsonObject> CallAsync(string path, AuthenticationHeaderValue token, JsonObject? payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, new Uri(Api, path));
        request.Headers.Authorization = token;
        if (payload is not null)
            request.Content = JsonContent.Create(payload);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new RouteDeliveryException("retryable", "slack_rate_limited", RouteOptions.RetryDelay(response.Headers));
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var outcome = (int)response.StatusCode is 400 or 401 or 403 or 404 or 413 ? "rejected" : "unknown";
            throw new RouteDeliveryException(outcome, "slack_http_" + (int)response.StatusCode);
        }
        var result = await RouteOptions.ReadJsonAsync(response.Content, 256 * 1024, ct);
        if (result["ok"]?.GetValue<bool>() == true)
            return result;
        var code = result["error"]?.GetValue<string>() ?? "";
        if (code == "ratelimited")
            throw new RouteDeliveryException("retryable", "slack_rate_limited", TimeSpan.FromMinutes(1));
        if (Rejections.Contains(code))
            throw new RouteDeliveryException("rejected", "slack_" + code);
        throw new RouteDeliveryException("unknown", "slack_api_unconfirmed");
    }
}
