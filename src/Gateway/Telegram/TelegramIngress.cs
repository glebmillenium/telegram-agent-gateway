using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

public sealed record TelegramTopicUpdate(long ChatId, long TopicId, long MessageId, string Name);

internal sealed record GroupObservation(long Chat, string Type, string? Title, long? Topic,
    string? TopicName, string? TopicState, long MessageId, string? Membership, bool Migrated, int EventIndex);

public sealed record TelegramBatch(IReadOnlyList<JsonObject> Events, long NextOffset)
{
    internal List<GroupObservation> Groups { get; init; } = [];
    public IReadOnlyList<long> RejectedUpdateIds { get; init; } = [];
    public IReadOnlyList<TelegramTopicUpdate> TopicUpdates { get; init; } = [];
}

public static class TelegramIngress
{
    internal const long MaxId = (1L << 52) - 1;
    private static readonly JsonSerializerOptions EnvelopeJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Identity evidence only; these fields never prevent routing an addressed message.
    private static readonly string[] NonDirectOrigins =
    [
        "forward_origin", "forward_from", "forward_from_chat", "forward_sender_name", "forward_date",
        "forward_signature", "forward_from_message_id", "is_automatic_forward", "sender_chat", "via_bot",
        "sender_business_bot", "via_business_bot", "business_connection_id", "is_from_offline",
        "guest_query_id", "guest_bot_caller_user", "guest_bot_caller_chat", "guest_bot", "sender_guest_bot", "via_guest_bot"
    ];

    internal static long Number(JsonNode? node, long min, long max)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number ||
            !long.TryParse(v.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
            || n < min || n > max)
            throw new InvalidDataException("Invalid Telegram integer.");
        return n;
    }

    private static long? OptionalId(JsonNode? node, long min, long max)
    {
        if (node is null) return null;
        return Number(node, min, max);
    }

    internal static string Name(BotConfig bot)
    {
        var name = bot.Options["username"]?.GetValue<string>() ?? bot.Id;
        return (name.StartsWith('@') ? name[1..] : name).ToLowerInvariant();
    }

    internal static JsonArray Scopes(BotConfig bot) => bot.Options["scopes"] as JsonArray ?? [];

    private static long? Topic(JsonNode? node) => OptionalId(node, 1, int.MaxValue);

    internal static string EventId(BotConfig bot, long chat, long? topic, long messageId) =>
        FormattableString.Invariant($"bot:{Name(bot)}:tg-{chat}-{topic ?? -1}-{messageId}");

    private static string UpdateEventId(BotConfig bot, long chat, long? topic, long messageId, long? revision) =>
        revision is long id
            ? FormattableString.Invariant($"{EventId(bot, chat, topic, messageId)}-u{id}")
            : EventId(bot, chat, topic, messageId);

    internal static string ReactionEventId(BotConfig bot, long chat, long? topic, long messageId, string fingerprint) =>
        FormattableString.Invariant($"{EventId(bot, chat, topic, messageId)}-r{fingerprint}");

    public static void ValidateOptions(BotConfig bot)
    {
        foreach (var (key, value) in bot.Options)
            if (value is null || key is not ("username" or "expected_bot_id" or "scopes" or "api_base" or "min_message_id"))
                throw new InvalidDataException("Unrecognized or empty Telegram option.");
        if (!Regex.IsMatch(Name(bot), @"\A[a-z][a-z0-9_]{4,31}\z"))
            throw new InvalidDataException("Invalid Telegram username.");
        if (bot.Options["expected_bot_id"] is {} identity) _ = Number(identity, 1, MaxId);
        if (bot.Options["min_message_id"] is {} minimum) _ = Number(minimum, 1, int.MaxValue);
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
        _ = TelegramTransport.TestOrigin(bot.Options);
    }

    internal static bool AllowsScope(BotConfig bot, long chat, long? topic) =>
        Scopes(bot).OfType<JsonObject>().Any(scope =>
            Number(scope["chat_id"], -MaxId, -1) == chat &&
            (scope["all_topics"]?.GetValue<bool>() == true || (!scope.ContainsKey("all_topics") && !scope.ContainsKey("topic_id")) || Topic(scope["topic_id"]) == topic));

    public static bool CanReply(BotConfig bot, JsonObject eventEnvelope)
    {
        var eventType = (string?)eventEnvelope["type"];
        if (eventType is not ("telegram.message.created" or "telegram.message.edited" or "telegram.message.pinned" or
                "telegram.message.reaction" or "telegram.message.reaction_count") ||
            eventEnvelope["data"] is not JsonObject data ||
            (string?)data["provenance"] is not (null or "human" or "telegram" or "gateway_bot"))
            return false;
        var chat = Number(data["chat_id"], -MaxId, -1);
        var topic = Topic(data["topic_id"]);
        var mid = Number(data["message_id"], 1, int.MaxValue);
        var revision = OptionalId(data["telegram_update_id"], 0, long.MaxValue - 1);
        if (eventType != "telegram.message.created" && revision is null) return false;
        // Transport authorization is based on the addressed bot's scoped stored event,
        // never on whether Telegram describes the sender as a human or as a bot.
        var fingerprint = (string?)data["telegram_reaction_fingerprint"];
        var expectedId = eventType is "telegram.message.reaction" or "telegram.message.reaction_count" &&
            fingerprint is { Length: 32 } && fingerprint.All(char.IsAsciiHexDigitLower)
            ? ReactionEventId(bot, chat, topic, mid, fingerprint)
            : UpdateEventId(bot, chat, topic, mid, revision);
        return (string?)eventEnvelope["eventId"] == expectedId &&
            AllowsScope(bot, chat, topic) &&
            (data["agent_recipient"] is null || (string?)data["agent_recipient"] == bot.Id);
    }

    internal static bool ValidTopicName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.EnumerateRunes().Count() <= 128 &&
        !name.Any(char.IsControl);

    internal static string? MemberStatus(JsonNode? member) => (string?)member?["status"] switch
    {
        "restricted" => (bool?)member["is_member"] switch { true => "restricted", false => "left", null => null },
        "member" or "administrator" or "creator" or "left" or "kicked" => (string?)member["status"],
        _ => null
    };

    private static GroupObservation? Observe(JsonObject payload, string kind, int eventIndex)
    {
        if (payload["chat"] is not JsonObject chat) throw new InvalidDataException("Missing Telegram chat.");
        if ((string?)chat["type"] is not ("group" or "supergroup")) return null;
        var id = Number(chat["id"], -MaxId, -1);
        var created = payload["forum_topic_created"];
        var topicState = created is not null || payload["forum_topic_reopened"] is not null ? "active" :
            payload["forum_topic_closed"] is not null ? "closed" : null;
        var mid = kind == "my_chat_member" ? 0 : Number(payload["message_id"], 0, int.MaxValue);
        var topic = Topic(payload["message_thread_id"]) ?? (created is not null && mid > 0 ? mid : (long?)null);
        var title = (created ?? payload["forum_topic_edited"])?["name"] is JsonValue value &&
            value.TryGetValue<string>(out var name) && ValidTopicName(name) ? name : null;
        // my_chat_member is Telegram's update about the polling bot itself.
        var membership = kind == "my_chat_member" ? MemberStatus(payload["new_chat_member"]) : null;
        return new(id, (string)chat["type"]!, (string?)payload["new_chat_title"] ?? (string?)chat["title"],
            topic, title, topicState, mid, membership, payload["migrate_to_chat_id"] is not null, eventIndex);
    }

    // A batch is parsed completely before the caller opens the cursor transaction.
    public static TelegramBatch Normalize(BotConfig bot, JsonArray updates, long offset,
        Func<long, long?, long, bool> isOwnReply, Func<long, long, (bool Found, long? Topic)>? lookupMessage = null,
        Func<long, long, (bool Found, long? Topic)>? lookupReactionMessage = null,
        Func<long, long?, bool>? receiveAll = null)
    {
        if (offset < 0 || updates.Count > 100) throw new InvalidDataException("Invalid Telegram batch.");
        var seen = new HashSet<long>();
        var events = new List<JsonObject>();
        var rejected = new List<long>();
        var groups = new List<GroupObservation>();
        var topicUpdates = new List<TelegramTopicUpdate>();
        var acceptedTopics = new Dictionary<(long Chat, long Message), long?>();
        (bool Found, long? Topic) Lookup(long chat, long mid) =>
            acceptedTopics.TryGetValue((chat, mid), out var topic) ? (true, topic) : lookupMessage?.Invoke(chat, mid) ?? (false, null);
        (bool Found, long? Topic) LookupReaction(long chat, long mid)
        {
            var known = Lookup(chat, mid);
            return known.Found ? known : lookupReactionMessage?.Invoke(chat, mid) ?? known;
        }

        var nextOffset = offset;
        var name = Name(bot);
        if (!Regex.IsMatch(name, @"\A[a-z][a-z0-9_]{4,31}\z"))
            throw new InvalidDataException("Invalid configured Telegram username.");
        // Expand only ASCII letter pairs. Word boundaries remain Unicode-aware.
        var handle = string.Concat(name.Select(c => char.IsAsciiLetter(c)
            ? $"[{char.ToLowerInvariant(c)}{char.ToUpperInvariant(c)}]" : c.ToString()));
        var mention = new Regex(@"(?<![\w.!#$%&'*+/=?^\x60{|}~@-])(?:/[A-Za-z0-9_]{1,32})?@" + handle +
            @"(?![\w@-]|\.\w)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        foreach (var node in updates)
        {
            if (node is not JsonObject update) throw new InvalidDataException("Invalid Telegram update.");
            var updateId = Number(update["update_id"], offset, long.MaxValue - 1);
            if (!seen.Add(updateId)) throw new InvalidDataException("Duplicate Telegram update ID.");
            nextOffset = Math.Max(nextOffset, updateId + 1);
            var kinds = update.Where(entry => entry.Key is "message" or "edited_message" or
                "business_message" or "edited_business_message" or "guest_message" or
                "message_reaction" or "message_reaction_count" or "my_chat_member").ToArray();
            if (kinds.Length == 0) continue;
            var kind = kinds[0].Key;
            JsonObject? ev;
            try
            {
                if (kinds.Length != 1 || update.Count != 2 || kinds[0].Value is not JsonObject payload)
                    throw new InvalidDataException("Ambiguous Telegram message.");
                if (Observe(payload, kind, events.Count) is not { } observed) continue;
                groups.Add(observed);
                if (kind == "my_chat_member" || observed.MessageId == 0 || observed.Migrated ||
                    payload.ContainsKey("new_chat_title") || payload.ContainsKey("migrate_from_chat_id") ||
                    payload.ContainsKey("new_chat_members") || payload.ContainsKey("left_chat_member") ||
                    payload.ContainsKey("forum_topic_closed") || payload.ContainsKey("forum_topic_reopened") ||
                    payload.ContainsKey("general_forum_topic_hidden") || payload.ContainsKey("general_forum_topic_unhidden"))
                    continue;
                if (kind == "message" && (payload.ContainsKey("forum_topic_created") || payload.ContainsKey("forum_topic_edited")))
                {
                    if (observed is { Type: "supergroup", Topic: long thread, TopicName: string title } &&
                        AllowsScope(bot, observed.Chat, thread))
                        topicUpdates.Add(new(observed.Chat, thread, observed.MessageId, title));
                    continue;
                }
                if (payload.ContainsKey("pinned_message"))
                {
                    if (kind != "message" || payload["pinned_message"] is not JsonObject pinned) continue;
                    var pinnedId = Number(pinned["message_id"], 1, int.MaxValue);
                    if (Number(pinned["chat"]?["id"], -MaxId, -1) != observed.Chat) continue;
                    var original = Lookup(observed.Chat, pinnedId);
                    var known = original.Found ? original : lookupReactionMessage?.Invoke(observed.Chat, pinnedId) ?? original;
                    var thread = Topic(pinned["message_thread_id"]) ?? observed.Topic ?? known.Topic;
                    if ((observed.Topic is not null && observed.Topic != thread) || (known.Found && known.Topic != thread)) continue;
                    // InaccessibleMessage omits the thread. Do not guess General for an unknown forum target.
                    if (thread is null && ((bool?)pinned["is_topic_message"] == true || (bool?)payload["is_topic_message"] == true ||
                        (!known.Found && (bool?)payload["chat"]?["is_forum"] == true && (long?)pinned["date"] == 0))) continue;
                    if (thread != observed.Topic) groups[^1] = observed = observed with { Topic = thread };
                    ev = ReadPin(bot, payload, pinned, observed, updateId, pinnedId, original.Found, receiveAll);
                }
                else
                    ev = kind is "message_reaction" or "message_reaction_count"
                        ? ReadReaction(bot, payload, observed, kind, updateId, LookupReaction, isOwnReply)
                        : ReadMessage(bot, payload, observed, kind, updateId, mention, isOwnReply, Lookup, receiveAll);
            }
            catch (Exception failure) when (failure is InvalidDataException or InvalidOperationException or
                FormatException or RegexMatchTimeoutException)
            {
                // A valid update ID lets the next pull move past this payload without
                // losing other messages in the batch. Keep identifiers, never payloads.
                rejected.Add(updateId);
                continue;
            }
            if (ev is not null)
            {
                events.Add(ev);
                if ((kind is "message" or "edited_message") && (string?)ev["type"] != "telegram.message.pinned")
                {
                    var data = ev["data"]!;
                    acceptedTopics[((long)data["chat_id"]!, (long)data["message_id"]!)] = (long?)data["topic_id"];
                }
            }
        }
        return new TelegramBatch(events, nextOffset) { RejectedUpdateIds = rejected, TopicUpdates = topicUpdates, Groups = groups };
    }

    private static JsonObject? ReadMessage(BotConfig bot, JsonObject message, GroupObservation observed, string kind, long updateId,
        Regex mention, Func<long, long?, long, bool> isOwnReply, Func<long, long, (bool Found, long? Topic)> lookup,
        Func<long, long?, bool>? receiveAll)
    {
        var chat = observed.Chat;
        var topic = observed.Topic;
        if (message.ContainsKey("is_topic_message") &&
            (message["is_topic_message"] is not JsonValue flag || !flag.TryGetValue<bool>(out var isTopic) || (isTopic && topic is null)))
            throw new InvalidDataException("Inconsistent Telegram topic.");
        var mid = observed.MessageId;
        var edit = kind is "edited_message" or "edited_business_message";
        var prior = kind == "edited_message" ? lookup(chat, mid) : (Found: false, Topic: (long?)null);
        if (prior.Found && topic is null) topic = prior.Topic;
        if (!AllowsScope(bot, chat, topic)) return null;
        if (Encoding.UTF8.GetByteCount(message.ToJsonString(EnvelopeJson)) > 128 * 1024)
            throw new InvalidDataException("Oversized Telegram message.");
        if (bot.Options["min_message_id"] is {} minimum && mid < Number(minimum, 1, int.MaxValue)) return null;
        _ = Number(message["date"], 1, long.MaxValue - 1);
        var text = MessageText(message);
        var parent = message["reply_to_message"];
        var reply = OptionalId(parent?["message_id"], 1, int.MaxValue);
        // Telegram may attach a forum's topic-creation message as the implicit reply parent.
        var topicRoot = parent?["forum_topic_created"] is not null ||
            (topic is not null && reply == topic &&
             ((bool?)message["is_topic_message"] == true || (bool?)message["chat"]?["is_forum"] == true));
        var replyFromName = (string?)parent?["from"]?["username"];
        var addressed = mention.IsMatch(text) || (reply.HasValue && !topicRoot &&
            (isOwnReply(chat, topic, reply.Value) || string.Equals(replyFromName, Name(bot), StringComparison.OrdinalIgnoreCase))) ||
            prior.Found || (edit && isOwnReply(chat, topic, mid)) || kind == "guest_message";
        if (!addressed && !(kind is "message" or "edited_message" && receiveAll?.Invoke(chat, topic) == true))
            return null;

        var senderChat = OptionalId(message["sender_chat"]?["id"], -MaxId, -1);
        var sender = senderChat ?? OptionalId(message["from"]?["id"], 1, MaxId);
        // Keep the existing identity assertion for a direct ordinary Telegram user.
        // Unknown/indirect origins are accepted and delivered, but are never owner evidence.
        var directUser = kind == "message" && sender is not null &&
            message["from"]?["is_bot"] is JsonValue senderType && senderType.TryGetValue<bool>(out var isBot) && !isBot &&
            !NonDirectOrigins.Any(message.ContainsKey);
        long? revision = kind == "message" ? null : updateId;
        var envelope = Envelope(bot, chat, topic, mid, revision, sender, text, reply,
            edit ? "telegram.message.edited" : "telegram.message.created", directUser ? "human" : "telegram");
        var data = envelope["data"]!;
        if (revision.HasValue) data["telegram_update_kind"] = kind;
        if (senderChat is not null) data["sender_chat_id"] = senderChat;
        if (message["business_connection_id"] is JsonValue business) data["business_connection_id"] = business.DeepClone();
        if (message["guest_query_id"] is JsonValue guest) data["guest_query_id"] = guest.DeepClone();
        var attachments = TelegramAttachments.FromMessage(message);
        if (attachments.Count > 0) data["attachments"] = attachments;
        return envelope;
    }

    private static string MessageText(JsonObject message)
    {
        var textKey = message.ContainsKey("text") ? "text" : "caption";
        var text = message.ContainsKey(textKey) ? message[textKey]?.GetValue<string>() : "";
        if (text is null || text.EnumerateRunes().Count() > 16384) throw new InvalidDataException("Invalid Telegram text.");
        var end = 0;
        foreach (var rune in text.EnumerateRunes().Take(4000)) end += rune.Utf16SequenceLength;
        return text[..end];
    }

    private static string ActorName(JsonNode? actor, long? id) =>
        (string?)actor?["username"] is { Length: > 0 } username ? "@" + username :
        (string?)actor?["title"] ?? (string?)actor?["first_name"] ?? id?.ToString(CultureInfo.InvariantCulture) ?? "Telegram";

    private static JsonObject? ReadPin(BotConfig bot, JsonObject service, JsonObject pinned, GroupObservation observed,
        long updateId, long pinnedId, bool originalRecipient, Func<long, long?, bool>? receiveAll)
    {
        var chat = observed.Chat;
        var topic = observed.Topic;
        if (!AllowsScope(bot, chat, topic)) return null;
        var minimum = OptionalId(bot.Options["min_message_id"], 1, int.MaxValue) ?? 1;
        if (observed.MessageId < minimum) return null;
        // A quoted mention or the service message's implicit reply is not a new address.
        var available = OptionalId(pinned["date"], 0, long.MaxValue - 1) > 0 && pinnedId >= minimum;
        var author = available ? pinned["sender_chat"] ?? pinned["from"] : null;
        var authorId = OptionalId(author?["id"], -MaxId, MaxId);
        var own = (bool?)author?["is_bot"] == true && (bot.Options["expected_bot_id"] is { } expected
            ? authorId == Number(expected, 1, MaxId)
            : string.Equals((string?)author["username"], Name(bot), StringComparison.OrdinalIgnoreCase));
        if (!originalRecipient && !own && receiveAll?.Invoke(chat, topic) != true) return null;

        var actor = service["sender_chat"] ?? service["from"];
        var sender = OptionalId(actor?["id"], -MaxId, MaxId);
        var name = ActorName(actor, sender);
        var quoted = available && (bool?)pinned["has_protected_content"] != true ? MessageText(pinned) : "";
        var text = $"Закреплено сообщение №{pinnedId} · {name}" + (quoted.Length == 0 ? "" : "\n" + quoted);
        var envelope = Envelope(bot, chat, topic, observed.MessageId, updateId, sender, text, null,
            "telegram.message.pinned", "telegram");
        var data = envelope["data"]!;
        data["notification_only"] = true;
        data["telegram_update_kind"] = "pinned_message";
        data["telegram_pin_date"] = Number(service["date"], 1, long.MaxValue - 1);
        data["sender_name"] = name;
        if (service["sender_chat"] is not null) data["sender_chat_id"] = sender;
        data["pinned_message_id"] = pinnedId;
        if (authorId is not null) data["pinned_sender_id"] = authorId;
        if (quoted.Length != 0) data[pinned.ContainsKey("text") ? "pinned_text" : "pinned_caption"] = quoted;
        return envelope;
    }

    private static JsonObject? ReadReaction(BotConfig bot, JsonObject reaction, GroupObservation observed, string kind, long updateId,
        Func<long, long, (bool Found, long? Topic)> lookup, Func<long, long?, long, bool> isOwnReply)
    {
        var chat = observed.Chat;
        var mid = observed.MessageId;
        // Telegram omits the topic from reactions. Recover it from the stored message
        // rather than mistakenly posting an event from a forum topic in General.
        var parent = lookup(chat, mid);
        if (!parent.Found && !isOwnReply(chat, null, mid)) return null;
        if (!AllowsScope(bot, chat, parent.Topic)) return null;
        // Telegram does not normally emit individual bot-set reactions. Suppress them if exposed by a fixture or future API.
        if ((bool?)reaction["user"]?["is_bot"] == true) return null;
        var date = OptionalId(reaction["date"], 1, long.MaxValue - 1);
        var senderChat = OptionalId(reaction["actor_chat"]?["id"], -MaxId, -1);
        var sender = senderChat ?? OptionalId(reaction["user"]?["id"], 1, MaxId);
        var aggregate = kind == "message_reaction_count";
        var name = ActorName(reaction["actor_chat"] ?? reaction["user"], sender);
        string change, description;
        if (aggregate)
        {
            if (reaction["reactions"] is not JsonArray counts) return null;
            change = "count";
            var totals = counts.Select(c => $"{ReactionLabel(c?["type"])} × {c?["total_count"]}");
            description = $"Реакции на сообщение №{mid} · " + (counts.Count == 0 ? "нет реакций" : string.Join(", ", totals));
        }
        else
        {
            if (sender is null || reaction["old_reaction"] is not JsonArray before || reaction["new_reaction"] is not JsonArray after)
                return null;
            var oldSet = before.Select(ReactionLabel).ToHashSet();
            var newSet = after.Select(ReactionLabel).ToHashSet();
            if (oldSet.SetEquals(newSet)) return null;
            change = oldSet.IsSubsetOf(newSet) ? "added" : newSet.IsSubsetOf(oldSet) ? "removed" : "changed";
            var previous = oldSet.Count == 0 ? "—" : string.Join(", ", oldSet);
            var current = newSet.Count == 0 ? "—" : string.Join(", ", newSet);
            description = $"Реакция на сообщение №{mid} · {name} · {previous} → {current}";
        }
        var envelope = Envelope(bot, chat, parent.Topic, mid, updateId, sender, description, null,
            aggregate ? "telegram.message.reaction_count" : "telegram.message.reaction", "telegram");
        var data = envelope["data"]!;
        data["notification_only"] = true;
        data["reaction_change"] = change;
        if (!aggregate) data["sender_name"] = name;
        data["telegram_update_kind"] = kind;
        if (date.HasValue) data["telegram_reaction_date"] = date;
        if (senderChat is not null) data["sender_chat_id"] = senderChat;
        foreach (var key in aggregate ? new[] { "reactions" } : new[] { "old_reaction", "new_reaction" })
            if (reaction[key] is JsonArray values) data[key] = values.DeepClone();
        return envelope;
    }

    private static string ReactionLabel(JsonNode? reaction) => (string?)reaction?["type"] switch
    {
        "emoji" => (string)reaction["emoji"]!,
        "custom_emoji" => $"custom_emoji:{reaction["custom_emoji_id"]}",
        "paid" => "⭐",
        _ => reaction?.ToJsonString() ?? "—"
    };

    private static JsonObject Envelope(BotConfig bot, long chat, long? topic, long mid, long? revision,
        long? sender, string text, long? reply, string type, string provenance)
    {
        var id = UpdateEventId(bot, chat, topic, mid, revision);
        var data = new JsonObject
        {
            ["chat_id"] = chat, ["topic_id"] = topic, ["message_id"] = mid, ["text"] = text,
            ["sender_id"] = sender,
            ["task_id"] = revision is null
                ? FormattableString.Invariant($"bot:{Name(bot)}:tg:{chat}:{topic ?? -1}:{mid}") : id,
            ["reply_to_message_id"] = reply, ["chain_depth"] = 0,
            ["content_is_untrusted"] = true, ["provenance"] = provenance
        };
        if (revision.HasValue) data["telegram_update_id"] = revision;
        return new JsonObject { ["eventId"] = id, ["type"] = type, ["data"] = data };
    }
}
