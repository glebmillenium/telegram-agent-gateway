using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

public sealed class TelegramRejectedException(string message, int? code = null, int? retryAfter = null,
    string? reason = null, bool safeToRetry = false) : Exception(message)
{
    public int? Code { get; } = code;
    public int? RetryAfter { get; } = retryAfter;
    public string? Reason { get; } = reason;
    public bool SafeToRetry { get; } = safeToRetry;
}

public sealed class TelegramUncertainException() : Exception("Telegram send outcome is unknown.");

public sealed partial class TelegramTransport(HttpClient http, GatewayStore? store = null)
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, string> verified = new(StringComparer.Ordinal);

    // Only the local operator can set the test origin. Incoming messages never supply an endpoint or method.
    private static (Uri Endpoint, long BotId) Credentials(BotConfig bot)
    {
        var token = Environment.GetEnvironmentVariable(bot.TokenEnv);
        if (token is null || !Regex.IsMatch(token, @"\A[1-9][0-9]{0,15}:[A-Za-z0-9_-]{1,256}\z") ||
            !long.TryParse(token.AsSpan(0, token.IndexOf(':')), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id > TelegramIngress.MaxId)
            throw new TelegramRejectedException("Telegram token missing or invalid.");
        if (bot.Options["expected_bot_id"] is {} expected && TelegramIngress.Number(expected, 1, TelegramIngress.MaxId) != id)
            throw new TelegramRejectedException("Configured Telegram bot ID differs from token identity.");
        return (new Uri($"{TestOrigin(bot.Options)}/bot{token}/"), id);
    }

    internal static string TestOrigin(JsonObject options)
    {
        if (options["api_base"] is {} configured)
        {
            if (!Uri.TryCreate(configured.GetValue<string>(), UriKind.Absolute, out var url) ||
                !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment) ||
                url.AbsolutePath != "/" || !(url.Scheme == "http" && IPAddress.TryParse(url.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip)))
                throw new InvalidDataException("Test Telegram API must use a loopback HTTP origin.");
            return url.GetLeftPart(UriPartial.Authority);
        }
        return "https://api.telegram.org";
    }

    private Task<JsonNode> RequestAsync(Uri endpoint, string method, JsonObject payload, int seconds, CancellationToken ct) =>
        RequestAsync(endpoint,method,JsonContent.Create(payload),seconds,ct,
            method is "sendMessage" or "setMessageReaction",payload["reply_parameters"] is not null);

    private async Task<JsonNode> RequestAsync(Uri endpoint, string method, HttpContent content, int seconds, CancellationToken ct,
        bool mutatesTelegram, bool hasReply)
    {
        using var ownedContent = content;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, method)) { Content = ownedContent };
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (res.Content.Headers.ContentLength > MaxResponseBytes) throw new InvalidDataException();
            using var bytes = new MemoryStream();
            await using var stream = await res.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[8192];
            int length;
            while ((length = await stream.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (bytes.Length + length > MaxResponseBytes) throw new InvalidDataException();
                bytes.Write(buffer, 0, length);
            }
            var body = JsonNode.Parse(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)) as JsonObject;
            if (body?["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var success))
                throw new InvalidDataException();
            if (!success)
            {
                var code = OptionalNumber(body["error_code"], 400, 599);
                var retry = OptionalNumber((body["parameters"] as JsonObject)?["retry_after"], 1, 86400);
                if (mutatesTelegram && (code is null or >= 500 || (int)res.StatusCode >= 500))
                    throw new TelegramUncertainException();
                string? reason = mutatesTelegram && code == 400 && hasReply &&
                    body["description"] is JsonValue desc && desc.TryGetValue<string>(out var description) &&
                    MissingReplyParent(description) ? "telegram_reply_parent_missing" : null;
                if (method is "getChat" or "getChatMember" && code == 403 && (string?)body["description"] is { } message &&
                    (message.Contains("bot was kicked", StringComparison.OrdinalIgnoreCase) ||
                     message.Contains("bot is not a member", StringComparison.OrdinalIgnoreCase)))
                    reason = "not_member";
                bool safeReadRetry = !mutatesTelegram && ((int)res.StatusCode >= 500 || code is >= 500);
                throw new TelegramRejectedException("Telegram explicitly rejected the request.", code, retry,
                    reason ?? (safeReadRetry ? "telegram_preflight_unavailable" : null), safeReadRetry);
            }
            if (!res.IsSuccessStatusCode || body["result"] is not {} result) throw new InvalidDataException();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TelegramRejectedException) { throw; }
        catch (TelegramUncertainException) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            // HttpClient exceptions can contain the token-bearing request URI.
            if (mutatesTelegram)
            {
                // DNS failure is known to occur before connecting; all ambiguous POST failures remain unknown.
                if (e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError })
                    throw new TelegramRejectedException("Telegram address could not be resolved.",
                        reason: "telegram_preflight_unavailable", safeToRetry: true);
                throw new TelegramUncertainException();
            }
            throw new TelegramRejectedException("Telegram read was unavailable or invalid.",
                reason: "telegram_preflight_unavailable", safeToRetry: true);
        }
    }

    private static bool MissingReplyParent(string description) =>
        description.Contains("message to be replied not found", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("message to be replied to not found", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("message to reply not found", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("replied message not found", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("reply_message_not_found", StringComparison.OrdinalIgnoreCase);

    internal const int MaxAttachmentBytes = 20 * 1024 * 1024;

    internal async Task<byte[]> DownloadAttachmentAsync(BotConfig bot, string fileId, CancellationToken ct)
    {
        if (!TelegramAttachments.IsFileId(fileId)) throw new ApiError("attachment_unavailable", 404);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var (endpoint, _) = Credentials(bot);
            var info = await RequestAsync(endpoint, "getFile", new JsonObject { ["file_id"] = fileId }, 10, deadline.Token);
            if (info["file_size"] is JsonValue size && size.TryGetValue<long>(out var expected) && expected > MaxAttachmentBytes)
                throw new ApiError("attachment_too_large", 413);
            var path = (string?)info["file_path"];
            if (path is null || path.Length > 1024 || path.Split('/').Any(s =>
                    s is "." or ".." || !Regex.IsMatch(s, @"\A[A-Za-z0-9_.-]+\z")))
                throw new InvalidDataException();
            var fileUri = new Uri(TestOrigin(bot.Options) + "/file" + endpoint.AbsolutePath + path);
            using var response = await http.GetAsync(fileUri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxAttachmentBytes) throw new ApiError("attachment_too_large", 413);
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await input.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (output.Length + read > MaxAttachmentBytes) throw new ApiError("attachment_too_large", 413);
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is TelegramRejectedException or HttpRequestException or IOException or InvalidDataException or InvalidOperationException or JsonException or ArgumentException or OperationCanceledException)
        {
            // Do not surface exceptions containing a credential-bearing Telegram URI.
            throw new ApiError("attachment_download_failed", 502);
        }
    }

    private static int? OptionalNumber(JsonNode? node, int minimum, int maximum) =>
        node is JsonValue number && number.TryGetValue<int>(out var value) && value >= minimum && value <= maximum ? value : null;

    private async Task<Uri> VerifiedEndpointAsync(BotConfig bot, CancellationToken ct)
    {
        var (endpoint, botId) = Credentials(bot);
        // Revalidate when credentials or scopes change and after every restart.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri + "\n" + bot.Options.ToJsonString())));
        if (verified.TryGetValue(bot.Id, out var cached) && key == cached) return endpoint;
        var me = await RequestAsync(endpoint, "getMe", [], 10, ct);
        if (TelegramIngress.Number(me["id"], 1, TelegramIngress.MaxId) != botId || me["is_bot"]?.GetValue<bool>() != true ||
            !string.Equals(me["username"]?.GetValue<string>(), TelegramIngress.Name(bot), StringComparison.OrdinalIgnoreCase))
            throw new TelegramRejectedException("Telegram bot identity does not match.");
        var webhook = await RequestAsync(endpoint, "getWebhookInfo", [], 10, ct);
        if (webhook["url"]?.GetValue<string>() != "")
            throw new TelegramRejectedException("An existing Telegram webhook prevents exclusive polling.");
        var chatIds = TelegramIngress.Scopes(bot).Select(scope =>
            TelegramIngress.Number(scope?["chat_id"], -TelegramIngress.MaxId, -1)).Distinct();
        foreach (var chatId in chatIds)
        {
            JsonNode chat;
            try { chat = await RequestAsync(endpoint, "getChat", new JsonObject { ["chat_id"] = chatId }, 10, ct); }
            catch (TelegramRejectedException error) when (error.Reason == "not_member")
            {
                store?.RecordMember(bot, chatId, "left", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                throw;
            }
            if (TelegramIngress.Number(chat["id"], -TelegramIngress.MaxId, -1) != chatId ||
                chat["type"]?.GetValue<string>() is not ("group" or "supergroup") ||
                !string.IsNullOrEmpty(chat["username"]?.GetValue<string>()) ||
                chat["active_usernames"] is JsonArray { Count: > 0 })
                throw new TelegramRejectedException("Telegram private group identity does not match.");
            var status = await CheckMembershipAsync(bot, chatId, ct, chat);
            if (status is not ("member" or "administrator" or "creator"))
                throw new TelegramRejectedException("Telegram bot is not a member of the configured group.");
        }
        verified[bot.Id] = key;
        return endpoint;
    }

    internal async Task<string?> CheckMembershipAsync(BotConfig bot, long chatId, CancellationToken ct, JsonNode? chat = null)
    {
        var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? status = null;
        try
        {
            var (endpoint, botId) = Credentials(bot);
            var member = await RequestAsync(endpoint, "getChatMember",
                new JsonObject { ["chat_id"] = chatId, ["user_id"] = botId }, 10, ct);
            if (TelegramIngress.Number(member["user"]?["id"], 1, TelegramIngress.MaxId) == botId)
                status = TelegramIngress.MemberStatus(member);
        }
        catch (TelegramRejectedException error) when (error.Reason == "not_member") { status = "left"; }
        catch (Exception error) when (error is TelegramRejectedException or InvalidDataException or InvalidOperationException)
        {
            if (chat is not null) throw;
        }
        finally
        {
            if (!ct.IsCancellationRequested) store?.RecordMember(bot, chatId, status, started, chat);
        }
        return status;
    }

    public async Task VerifyConnectionAsync(BotConfig bot, CancellationToken ct) =>
        _ = await VerifiedEndpointAsync(bot, ct);

    public async Task<TelegramBatch> PollAsync(BotConfig bot, long offset, Func<long, long?, long, bool> isOwnReply, CancellationToken ct,
        Func<long, long, (bool Found, long? Topic)>? lookupMessage = null,
        Func<long, long, (bool Found, long? Topic)>? lookupReactionMessage = null)
    {
        var endpoint = await VerifiedEndpointAsync(bot, ct);
        var request = new JsonObject
        {
            ["offset"] = offset, ["limit"] = 100, ["timeout"] = 25,
            ["allowed_updates"] = new JsonArray("message", "edited_message", "business_message",
                "edited_business_message", "guest_message", "message_reaction", "message_reaction_count", "my_chat_member")
        };
        var result = await RequestAsync(endpoint, "getUpdates", request, 35, ct);
        if (result is not JsonArray updates) throw new TelegramRejectedException("Invalid Telegram update batch.");
        return TelegramIngress.Normalize(bot, updates, offset, isOwnReply, lookupMessage, lookupReactionMessage,
            store is null ? null : (chat, topic) => store.ReceiveAll(bot, chat, topic));
    }

    internal async Task<JsonObject> SendStandingAsync(BotConfig bot, ReplySource source, long chat, int topic, string text, CancellationToken ct)
    {
        if (source.StandingChat != chat || source.StandingTopic != topic ||
            string.IsNullOrWhiteSpace(text) || text.Contains('\0') || text.EnumerateRunes().Count() > TelegramText.PartLimit)
            throw new TelegramRejectedException("Standing scope is not authorized.");
        var endpoint = await VerifiedEndpointAsync(bot, ct);
        var request = new JsonObject
        {
            ["chat_id"] = chat, ["text"] = text
        };
        if (topic > 0) request["message_thread_id"] = topic;
        var result = await RequestAsync(endpoint, "sendMessage", request, 30, ct);
        try
        {
            var mid = TelegramIngress.Number(result["message_id"], 1, int.MaxValue);
            if (TelegramIngress.Number(result["chat"]?["id"], -TelegramIngress.MaxId, -1) != chat ||
                (topic > 0 ? TelegramIngress.Number(result["message_thread_id"], 1, int.MaxValue) != topic : result["message_thread_id"] is not null && TelegramIngress.Number(result["message_thread_id"], 1, int.MaxValue) != 1))
                throw new TelegramUncertainException();
            return new JsonObject { ["chat_id"] = chat, ["topic_id"] = topic > 0 ? JsonValue.Create(topic) : null, ["message_id"] = mid,
                ["bot_reference"] = TelegramIngress.Name(bot), ["synthetic"] = false };
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException)
        { throw new TelegramUncertainException(); }
    }

    public async Task<JsonObject> SendReplyAsync(BotConfig bot, JsonObject ev, string text, CancellationToken ct, bool strictParentReceipt = false)
    {
        if (!TelegramIngress.CanReply(bot, ev)) throw new TelegramRejectedException("Telegram origin no longer authorized.");
        if (text.Length == 0 || text.Contains('\0') || text.EnumerateRunes().Count() > TelegramText.PartLimit)
            throw new TelegramRejectedException("Invalid reply text.");
        var data = (JsonObject)ev["data"]!;
        var chatId = TelegramIngress.Number(data["chat_id"], -TelegramIngress.MaxId, -1);
        long? topicId = data["topic_id"] is {} topic ? TelegramIngress.Number(topic, 1, int.MaxValue) : null;
        var original = TelegramIngress.Number(data["message_id"], 1, int.MaxValue);
        var request = new JsonObject
        {
            ["chat_id"] = chatId, ["text"] = text,
            ["reply_parameters"] = new JsonObject { ["message_id"] = original, ["allow_sending_without_reply"] = false }
        };
        if (topicId.HasValue) request["message_thread_id"] = topicId.Value;
        Uri endpoint;
        try { endpoint = await VerifiedEndpointAsync(bot, ct); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException)
        { throw new TelegramRejectedException("Telegram identity could not be verified."); }
        var result = await RequestAsync(endpoint, "sendMessage", request, 30, ct);
        try
        {
            var mid = TelegramIngress.Number(result["message_id"], 1, int.MaxValue);
            long? returnedTopic = result["message_thread_id"] is {} returned ? TelegramIngress.Number(returned, 1, int.MaxValue) : null;
            if (TelegramIngress.Number(result["chat"]?["id"], -TelegramIngress.MaxId, -1) != chatId || (returnedTopic != topicId && !(topicId is null && returnedTopic == 1)) ||
                (result["reply_to_message"] is {} parent
                    ? TelegramIngress.Number(parent["message_id"], 1, int.MaxValue) != original
                    : strictParentReceipt))
                throw new TelegramUncertainException();
            var receipt = new JsonObject { ["chat_id"] = chatId, ["topic_id"] = topicId, ["message_id"] = mid };
            if (strictParentReceipt) receipt["reply_to_message_id"] = original;
            return receipt;
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException)
        { throw new TelegramUncertainException(); }
    }
}
