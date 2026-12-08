using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

public sealed record TelegramBatch(IReadOnlyList<JsonObject> Events, long NextOffset);

public static class TelegramIngress
{
    internal const long MaxId = (1L << 52) - 1;
    private static readonly JsonSerializerOptions EnvelopeJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] IndirectOrigins =
    [
        "forward_origin", "forward_from", "forward_from_chat", "forward_sender_name", "forward_date",
        "forward_signature", "forward_from_message_id", "is_automatic_forward", "sender_chat", "via_bot",
        "sender_business_bot", "via_business_bot", "is_from_offline", "guest_bot_caller_user",
        "guest_bot_caller_chat", "guest_bot", "sender_guest_bot", "via_guest_bot"
    ];

    internal static long Number(JsonNode? node, long min, long max)
    {
        if (node is not JsonValue v || node.GetValueKind() != JsonValueKind.Number ||
            !long.TryParse(v.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
            || n < min || n > max)
            throw new InvalidDataException("Invalid Telegram integer.");
        return n;
    }

    internal static string Name(BotConfig bot)
    {
        var name = bot.Options["username"]?.GetValue<string>() ?? bot.Id;
        return (name.StartsWith('@') ? name[1..] : name).ToLowerInvariant();
    }

    internal static JsonArray Scopes(BotConfig bot) => bot.Options["scopes"] as JsonArray ?? [];

    private static long? Topic(JsonNode? node) => node is null ? null : Number(node, 1, int.MaxValue);

    internal static string EventId(BotConfig bot, long chat, long? topic, long messageId) =>
        FormattableString.Invariant($"bot:{Name(bot)}:tg-{chat}-{topic ?? -1}-{messageId}");

    public static void ValidateOptions(BotConfig bot)
    {
        foreach (var (key, value) in bot.Options)
            if (value is null || key is not ("username" or "expected_bot_id" or "scopes" or "allowed_sender_ids" or "api_base" or "min_message_id"))
                throw new InvalidDataException("Unrecognized or empty Telegram option.");
        if (!Regex.IsMatch(Name(bot), @"\A[a-z][a-z0-9_]{4,31}\z"))
            throw new InvalidDataException("Invalid Telegram username.");
        if (bot.Options["expected_bot_id"] is {} identity) _ = Number(identity, 1, MaxId);
        if (bot.Options["scopes"] is {} configuredScopes)
        {
            if (configuredScopes is not JsonArray scopes) throw new InvalidDataException("Telegram scopes must be an array.");
            foreach (var scopeNode in scopes)
            {
                if (scopeNode is not JsonObject scope || scope.Any(k => k.Key is not ("chat_id" or "topic_id" or "all_topics")))
                    throw new InvalidDataException("Invalid Telegram group scope.");
                _ = Number(scope["chat_id"], -MaxId, -1);
                var topic = Topic(scope["topic_id"]);
                if (scope.ContainsKey("all_topics") && (scope["all_topics"] is not JsonValue value ||
                    !value.TryGetValue<bool>(out var allTopics) || (allTopics && topic is not null)))
                    throw new InvalidDataException("Conflicting Telegram topic scope.");
            }
        }
        if (bot.Options["allowed_sender_ids"] is {} configuredSenders)
        {
            if (configuredSenders is not JsonArray senders) throw new InvalidDataException("Telegram sender IDs must be an array.");
            foreach (var sender in senders) _ = Number(sender, 1, MaxId);
        }
        _ = TelegramTransport.TestOrigin(bot.Options);
    }

    internal static bool AllowsScope(BotConfig bot, long chat, long? topic)
    {
        return Scopes(bot).OfType<JsonObject>().Any(scope =>
            Number(scope["chat_id"], -MaxId, -1) == chat &&
            (scope["all_topics"]?.GetValue<bool>() == true || (!scope.ContainsKey("all_topics") && !scope.ContainsKey("topic_id")) || Topic(scope["topic_id"]) == topic));
    }

    private static bool AllowsSender(BotConfig bot, long sender)
    {
        return bot.Options["allowed_sender_ids"] is not JsonArray senders ||
            senders.Any(node => Number(node, 1, MaxId) == sender);
    }

    public static bool CanReply(BotConfig bot, JsonObject eventEnvelope)
    {
        if (eventEnvelope["type"]?.GetValue<string>() != "telegram.message.created" ||
            eventEnvelope["data"] is not JsonObject data || data["provenance"]?.GetValue<string>() is not ("human" or "gateway_bot"))
            return false;
        var chat = Number(data["chat_id"], -MaxId, -1);
        var topic = Topic(data["topic_id"]);
        var mid = Number(data["message_id"], 1, int.MaxValue);
        return eventEnvelope["eventId"]?.GetValue<string>() == EventId(bot, chat, topic, mid)
                        &&
            (data["provenance"]?.GetValue<string>() == "gateway_bot"
                ? AllowsScope(bot, chat, topic) && data["agent_recipient"]?.GetValue<string>() == bot.Id
                : AllowsScope(bot, chat, topic) && AllowsSender(bot, Number(data["sender_id"], 1, MaxId)));
    }

    // A batch is parsed completely before the caller opens the cursor transaction.
    public static TelegramBatch Normalize(BotConfig bot, JsonArray updates, long offset, Func<long, long?, long, bool> isOwnReply)
    {
        if (offset < 0 || updates.Count > 100) throw new InvalidDataException("Invalid Telegram batch.");
        var seen = new HashSet<long>();
        var events = new List<JsonObject>();
        var nextOffset = offset;
        var name = Name(bot);
        if (!Regex.IsMatch(name, @"\A[a-z][a-z0-9_]{4,31}\z"))
            throw new InvalidDataException("Invalid configured Telegram username.");
        // Expand only ASCII letter pairs. Word boundaries remain Unicode-aware, as in the Python client.
        var handle = string.Concat(name.Select(c => char.IsAsciiLetter(c)
            ? $"[{char.ToLowerInvariant(c)}{char.ToUpperInvariant(c)}]" : c.ToString()));
        var mention = new Regex(@"(?<![\w.!#$%&'*+/=?^`{|}~@-])(?:/[A-Za-z0-9_]{1,32})?@" + handle +
            @"(?![\w@-]|\.\w)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        foreach (var node in updates)
        {
            if (node is not JsonObject update) throw new InvalidDataException("Invalid Telegram update.");
            var updateId = Number(update["update_id"], offset, long.MaxValue - 1);
            if (!seen.Add(updateId)) throw new InvalidDataException("Duplicate Telegram update ID.");
            nextOffset = Math.Max(nextOffset, updateId + 1);
            if (!update.ContainsKey("message")) continue;
            if (update.Count != 2 || update["message"] is not JsonObject message)
                throw new InvalidDataException("Ambiguous Telegram message.");
            var ev = ReadMessage(bot, message, mention, isOwnReply);
            if (ev is not null) events.Add(ev);
        }
        return new TelegramBatch(events, nextOffset);
    }

    private static JsonObject? ReadMessage(BotConfig bot, JsonObject message, Regex mention, Func<long, long?, long, bool> isOwnReply)
    {
        if (message.ContainsKey("business_connection_id") || message.ContainsKey("guest_query_id")) return null;
        if (message["chat"] is not JsonObject sourceChat) throw new InvalidDataException("Missing Telegram chat.");
        if (sourceChat["type"]?.GetValue<string>() is not ("group" or "supergroup")) return null;
        var chat = Number(sourceChat["id"], -MaxId, -1);
        var topic = Topic(message["message_thread_id"]);
        if (!AllowsScope(bot, chat, topic)) return null;
        if (message.ContainsKey("is_topic_message") &&
            (message["is_topic_message"] is not JsonValue flag || !flag.TryGetValue<bool>(out var isTopic) || (isTopic && topic is null)))
            throw new InvalidDataException("Inconsistent Telegram topic.");
        if (Encoding.UTF8.GetByteCount(message.ToJsonString(EnvelopeJson)) > 128 * 1024)
            throw new InvalidDataException("Oversized Telegram message.");
        var mid = Number(message["message_id"], 1, int.MaxValue);
        if (bot.Options["min_message_id"] is {} minimum && mid < Number(minimum, 1, int.MaxValue)) return null;
        _ = Number(message["date"], 1, long.MaxValue - 1);
        var textKey = message.ContainsKey("text") ? "text" : "caption";
        var text = message.ContainsKey(textKey) ? message[textKey]?.GetValue<string>() : "";
        if (text is null || text.EnumerateRunes().Count() > 16384) throw new InvalidDataException("Invalid Telegram text.");
        var end = 0;
        foreach (var rune in text.EnumerateRunes().Take(4000)) end += rune.Utf16SequenceLength;
        text = text[..end];
        long? reply = message.ContainsKey("reply_to_message")
            ? Number(message["reply_to_message"]?["message_id"], 1, int.MaxValue) : null;
        if (message["from"] is null) return null;
        var sender = Number(message["from"]!["id"], 1, MaxId);
        if (message["from"]!["is_bot"] is not JsonValue isBot || !isBot.TryGetValue<bool>(out var botOrigin))
            throw new InvalidDataException("Invalid Telegram sender.");
        if (botOrigin || IndirectOrigins.Any(message.ContainsKey) || !AllowsSender(bot, sender)) return null;
        if (!(reply.HasValue && isOwnReply(chat, topic, reply.Value)) && !mention.IsMatch(text)) return null;
        var envelope = new JsonObject
        {
            ["eventId"] = EventId(bot, chat, topic, mid),
            ["type"] = "telegram.message.created",
            ["data"] = new JsonObject
            {
                ["chat_id"] = chat, ["topic_id"] = topic, ["message_id"] = mid, ["text"] = text,
                ["sender_id"] = sender, ["task_id"] = FormattableString.Invariant($"bot:{Name(bot)}:tg:{chat}:{topic ?? -1}:{mid}"),
                ["reply_to_message_id"] = reply, ["chain_depth"] = 0,
                ["content_is_untrusted"] = true, ["provenance"] = "human"
            }
        };
        var attachments = TelegramAttachments.FromMessage(message);
        if (attachments.Count > 0) envelope["data"]!["attachments"] = attachments;
        return envelope;
    }
}
