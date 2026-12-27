using System.Text.Json.Nodes;

namespace TelegramGateway;

public sealed partial class GatewayStore
{
    // Message IDs are independent of which bot polls Telegram. Find only bots
    // previously addressed on this exact message, or that sent it themselves.
    private JsonArray ReactionParents(long chat, long mid) => Rows("""
        SELECT bot,topic FROM events
          WHERE chat=$p0 AND mid=$p1 AND json_extract(body,'$.type') IN
              ('telegram.message.created','telegram.message.edited')
        UNION
        SELECT e.bot,e.topic FROM replies r JOIN events e ON e.id=r.event
          WHERE e.chat=$p0 AND r.sent_mid=$p1 AND r.state='sent'
        UNION
        SELECT bot,NULLIF(NULLIF(topic,0),-1) FROM verified_outbound WHERE chat=$p0 AND mid=$p1
        UNION
        SELECT bot,topic FROM document_sends WHERE chat=$p0 AND sent_mid=$p1 AND state='sent'
        """, chat, mid);

    internal (bool Found, long? Topic) LookupReactionParent(long chat, long mid)
    {
        lock (gate)
        {
            var topics = ReactionParents(chat, mid).OfType<JsonObject>()
                .Select(p => (long?)p["topic"]).Distinct().Take(2).ToArray();
            return topics.Length == 1 ? (true, topics[0]) : (false, null);
        }
    }

    // Called in the same transaction that stores source events and moves the reader cursor.
    // Telegram's update_id belongs to each observer, so use the change itself for deduplication.
    private bool TryRouteTelegramReaction(BotConfig observer, JsonObject envelope)
    {
        var type = (string?)envelope["type"];
        if (type is not ("telegram.message.reaction" or "telegram.message.reaction_count")) return false;
        if (envelope["data"] is not JsonObject change || (string?)change["provenance"] != "telegram" ||
            change["telegram_reaction_date"] is not JsonValue date || !date.TryGetValue<long>(out var at))
            return true;

        var chat = (long)change["chat_id"]!;
        var topic = (long?)change["topic_id"];
        var mid = (long)change["message_id"]!;
        if (Absent(observer, chat) || !TelegramIngress.AllowsScope(observer, chat, topic)) return true;

        var isAggregate = type == "telegram.message.reaction_count";
        var actor = (long?)change["sender_id"];
        if (isAggregate ? change["reactions"] is not JsonArray :
            actor is null || change["old_reaction"] is not JsonArray || change["new_reaction"] is not JsonArray)
            return true;

        var parents = ReactionParents(chat, mid).OfType<JsonObject>().ToArray();
        // Reactions lack a topic on the wire. Never guess when stored sources disagree.
        if (parents.Any(p => (long?)p["topic"] != topic)) return true;
        var participants = parents.Select(p => (string)p["bot"]!).ToHashSet(StringComparer.Ordinal);
        if (participants.Count == 0) return true;

        var canonical = new JsonArray(JsonValue.Create(chat), JsonValue.Create(topic), JsonValue.Create(mid),
            JsonValue.Create(type), JsonValue.Create(actor), JsonValue.Create(at),
            CanonicalReactionSet(change["old_reaction"]), CanonicalReactionSet(change["new_reaction"]),
            CanonicalReactionSet(change["reactions"]));
        var fingerprint = Hash.Of(canonical.ToJsonString())[..32];

        foreach (var target in config.Bots.Where(b => (participants.Contains(b.Id) || ReceiveAll(b, chat, topic)) &&
                     TelegramIngress.AllowsScope(b, chat, topic) &&
                     (b.Options["min_message_id"] is not { } min || mid >= TelegramIngress.Number(min, 1, int.MaxValue))))
        {
            var relayed = envelope.DeepClone().AsObject();
            var id = TelegramIngress.ReactionEventId(target, chat, topic, mid, fingerprint);
            relayed["eventId"] = id;
            var data = relayed["data"]!.AsObject();
            data["task_id"] = id;
            data["telegram_reaction_fingerprint"] = fingerprint;
            data["telegram_observer_bot"] = observer.Id;
            AcceptEvent(target, relayed);
        }
        return true;
    }

    // Changes and count snapshots carry sets; if two observers receive different
    // array or object ordering, the normalized representation is still identical.
    private static JsonArray CanonicalReactionSet(JsonNode? value) => new(value is JsonArray list
        ? list.Select(CanonicalReaction).Select(x => x.ToJsonString()).Order(StringComparer.Ordinal)
            .Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()
        : []);

    private static JsonNode CanonicalReaction(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var value = new JsonObject();
            foreach (var (key, child) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                value[key] = child is null ? null : CanonicalReaction(child);
            return value;
        }
        if (node is JsonArray array)
            return new JsonArray(array.Select(child => child is null ? null : CanonicalReaction(child)).ToArray());
        return node?.DeepClone() ?? JsonValue.Create("null");
    }
}
