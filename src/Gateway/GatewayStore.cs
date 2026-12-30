using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

public sealed record StoredEvent(string Bot, string Fingerprint, JsonObject Envelope);
public sealed record DeliveryJob(string EventId, int Attempt, StoredEvent Event);
public sealed record ReplyJob(string EventId, string Source, string Key, string Text, int Attempt, StoredEvent Event,
    JsonObject? Progress = null);
public sealed record SavedCallback(string EventId, string Route, string Text, int Attempts, StoredEvent Event);
public sealed class ApiError(string code, int status = 400) : Exception(code)
{
    public int Status { get; } = status;
}

public sealed partial class GatewayStore : IDisposable
{
    private readonly object gate = new();
    private readonly GatewayConfig config;
    private readonly FileStream owner;
    private readonly SqliteConnection db;
    private SqliteTransaction? transaction;
    private const string Marker = "telegram-agent-gateway-dotnet/v1";

    public GatewayStore(GatewayConfig config)
    {
        this.config = config;
        var directory = Directory.CreateDirectory(config.StateDirectory);
        var markerPath = Path.Combine(directory.FullName, ".gateway-format");
        var lockPath = Path.Combine(directory.FullName, ".gateway-lock");
        if (!File.Exists(markerPath) && directory.EnumerateFileSystemInfos().Any())
            throw new InvalidDataException("Use a new empty state directory for this gateway");
        owner = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (!File.Exists(markerPath))
                File.WriteAllText(markerPath, Marker);
            if (File.ReadAllText(markerPath) != Marker)
                throw new InvalidDataException("Unrecognized state directory");
            db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "gateway-dotnet.sqlite"),
                Pooling = false
            }.ToString());
            try
            {
                db.Open();
                Execute("""
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=FULL;
                    PRAGMA foreign_keys=ON;
                    CREATE TABLE IF NOT EXISTS events(
                        id TEXT PRIMARY KEY, bot TEXT NOT NULL, policy TEXT NOT NULL, body TEXT NOT NULL,
                        chat INTEGER NOT NULL, topic INTEGER, mid INTEGER NOT NULL);
                    CREATE INDEX IF NOT EXISTS history ON events(bot,chat,topic,mid);
                    CREATE TABLE IF NOT EXISTS offsets(bot TEXT PRIMARY KEY, next INTEGER NOT NULL);
                    CREATE TABLE IF NOT EXISTS telegram_topic_names(
                        chat INTEGER NOT NULL, topic INTEGER NOT NULL, mid INTEGER NOT NULL,
                        name TEXT NOT NULL, PRIMARY KEY(chat,topic));
                    CREATE TABLE IF NOT EXISTS verified_outbound(bot TEXT NOT NULL, chat INTEGER NOT NULL, topic INTEGER NOT NULL, mid INTEGER NOT NULL, PRIMARY KEY(bot,chat,topic,mid));
                    CREATE TABLE IF NOT EXISTS telegram_text_parts(
                        chat INTEGER NOT NULL, mid INTEGER NOT NULL, sender INTEGER NOT NULL,
                        PRIMARY KEY(chat,mid));
                    CREATE TABLE IF NOT EXISTS deliveries(
                        event TEXT NOT NULL REFERENCES events(id), bot TEXT NOT NULL, route TEXT NOT NULL,
                        state TEXT NOT NULL DEFAULT 'queued', attempts INTEGER NOT NULL DEFAULT 0,
                        due INTEGER NOT NULL DEFAULT 0, receipt TEXT, error TEXT, PRIMARY KEY(event,route));
                    CREATE INDEX IF NOT EXISTS due_routes ON deliveries(bot,route,state,due);
                    CREATE TABLE IF NOT EXISTS replies(
                        event TEXT NOT NULL REFERENCES events(id), source TEXT NOT NULL, key TEXT NOT NULL, text TEXT NOT NULL,
                        state TEXT NOT NULL DEFAULT 'queued', attempts INTEGER NOT NULL DEFAULT 0, due INTEGER NOT NULL DEFAULT 0,
                        receipt TEXT, error TEXT, sent_mid INTEGER, PRIMARY KEY(event,source,key));
                    CREATE INDEX IF NOT EXISTS pending_replies ON replies(state,due);
                    CREATE INDEX IF NOT EXISTS returned_messages ON replies(sent_mid,event);
                    CREATE TABLE IF NOT EXISTS trace(event TEXT NOT NULL REFERENCES events(id),actor TEXT,phase TEXT NOT NULL,
                        at INTEGER NOT NULL DEFAULT(unixepoch()),code TEXT);
                    CREATE INDEX IF NOT EXISTS event_trace ON trace(event);
                    CREATE TABLE IF NOT EXISTS routed_event_reads(
                        event TEXT NOT NULL REFERENCES events(id), source TEXT NOT NULL,
                        at_ms INTEGER NOT NULL, returned_text TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS routed_event_reads_time ON routed_event_reads(at_ms);
                    CREATE TABLE IF NOT EXISTS callbacks(
                        event TEXT NOT NULL REFERENCES events(id), route TEXT NOT NULL, text TEXT NOT NULL,
                        attempts INTEGER NOT NULL DEFAULT 0, due INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL DEFAULT 'queued',
                        PRIMARY KEY(event,route));
                    """);
                Execute("""
                    CREATE TABLE IF NOT EXISTS standing_drafts(
                      id TEXT PRIMARY KEY, bot TEXT NOT NULL, source TEXT NOT NULL, policy TEXT NOT NULL,
                      chat INTEGER NOT NULL, topic INTEGER NOT NULL, text TEXT NOT NULL, task TEXT NOT NULL,
                      digest TEXT NOT NULL, state TEXT NOT NULL, expiry INTEGER NOT NULL, started INTEGER, receipt TEXT,
                      UNIQUE(bot,source,policy,digest));
                    CREATE INDEX IF NOT EXISTS standing_drafts_by_bot ON standing_drafts(bot,state,started);
                    CREATE TABLE IF NOT EXISTS document_sends(
                        bot TEXT NOT NULL, source TEXT NOT NULL, request TEXT NOT NULL, digest TEXT NOT NULL,
                        chat INTEGER NOT NULL, topic INTEGER, parent INTEGER, event TEXT, filename TEXT NOT NULL,
                        bytes INTEGER NOT NULL, caption TEXT NOT NULL, media_kind TEXT NOT NULL DEFAULT 'document', state TEXT NOT NULL,
                        started INTEGER NOT NULL DEFAULT(unixepoch()), receipt TEXT, error TEXT, sent_mid INTEGER,
                        PRIMARY KEY(bot,source,request));
                    CREATE INDEX IF NOT EXISTS document_sends_by_time ON document_sends(started);
                    """);
                InitializeDeliveryReactions();
                InitializeGroups();
                if (Scalar("SELECT 1 FROM pragma_table_info('document_sends') WHERE name='media_kind'") is null)
                    Execute("ALTER TABLE document_sends ADD COLUMN media_kind TEXT NOT NULL DEFAULT 'document'");
                // An interrupted remote write may already have succeeded. Never replay it automatically.
                Write(() =>
                {
                    Execute("UPDATE standing_drafts SET state='unknown' WHERE state='sending'");
                    Execute("UPDATE document_sends SET state='unknown',error='interrupted' WHERE state='sending'");
                    Execute("CREATE TEMP TABLE active_policy(bot TEXT PRIMARY KEY,policy TEXT NOT NULL)");
                    foreach (var bot in config.Bots)
                    {
                        Execute("INSERT INTO offsets(bot,next) VALUES($p0,0) ON CONFLICT(bot) DO NOTHING", bot.Id);
                        Execute("INSERT INTO active_policy VALUES($p0,$p1)", bot.Id, bot.Fingerprint());
                    }
                    Execute("INSERT INTO trace(event,actor,phase,code) SELECT event,route,'delivery_unknown','interrupted' FROM deliveries WHERE state='delivering'");
                    Execute("UPDATE deliveries SET state='unknown', error='interrupted' WHERE state='delivering'");
                    Execute("INSERT INTO trace(event,actor,phase,code) SELECT event,source,'telegram_unknown','interrupted' FROM replies WHERE state='sending'");
                    Execute("UPDATE replies SET state='unknown', error='interrupted' WHERE state='sending'");
                    const string stale = " WHERE state='queued' AND event IN (SELECT e.id FROM events e LEFT JOIN active_policy a ON a.bot=e.bot AND a.policy=e.policy WHERE a.bot IS NULL)";
                    Execute("INSERT INTO trace(event,actor,phase,code) SELECT event,route,'delivery_revoked','policy_changed' FROM deliveries" + stale);
                    Execute("UPDATE deliveries SET state='revoked',error='policy_changed'" + stale);
                    Execute("UPDATE replies SET state='revoked',error='policy_changed'" + stale);
                    Execute("UPDATE callbacks SET state='revoked'" + stale);
                    return true;
                });
            }
            catch { db.Dispose(); throw; }
        }
        catch { owner.Dispose(); throw; }
    }

    private T Write<T>(Func<T> action)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            transaction = tx;
            try
            {
                var result = action();
                tx.Commit();
                return result;
            }
            finally { transaction = null; }
        }
    }

    private SqliteCommand Command(string sql, params object?[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        for (var i = 0; i < values.Length; i++)
            cmd.Parameters.AddWithValue($"$p{i}", values[i] ?? DBNull.Value);
        return cmd;
    }

    private int Execute(string sql, params object?[] values)
    {
        using var cmd = Command(sql, values);
        return cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params object?[] values)
    {
        using var cmd = Command(sql, values);
        return cmd.ExecuteScalar();
    }

    private JsonArray Rows(string sql, params object?[] values)
    {
        using var cmd = Command(sql, values);
        using var reader = cmd.ExecuteReader();
        var rows = new JsonArray();
        while (reader.Read())
        {
            var row = new JsonObject();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                string name = reader.GetName(i);
                row[name] = reader.IsDBNull(i) ? null : name == "receipt" ? JsonNode.Parse(reader.GetString(i))
                    : reader.GetFieldType(i) == typeof(long) ? JsonValue.Create(reader.GetInt64(i)) : JsonValue.Create(reader.GetString(i));
            }
            rows.Add(row);
        }
        return rows;
    }

    private void Trace(string id, string? actor, string phase, string? code = null) =>
        Execute("INSERT INTO trace(event,actor,phase,code) VALUES($p0,$p1,$p2,$p3)", id, actor, phase, code);

    internal void RecordRoutedEventRead(string id, string source, string text)
    {
        // A routed event body may be enriched after ingress. Keep the text actually issued,
        // not a later projection, without duplicating the full response or its credentials.
        lock (gate) Execute("INSERT INTO routed_event_reads VALUES($p0,$p1,$p2,$p3)",
            id, source, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), text);
    }

    public long GetOffset(string botId)
    {
        lock (gate) return (long?)Scalar("SELECT next FROM offsets WHERE bot=$p0", botId) ?? 0;
    }

    internal JsonObject PresentWithTopicName(JsonObject envelope)
    {
        var view = (JsonObject)envelope.DeepClone();
        if (view["data"] is not JsonObject data || (long?)data["topic_id"] is not { } topic ||
            (long?)data["chat_id"] is not { } chat) return view;
        string? title;
        lock (gate) title = (string?)Scalar("SELECT name FROM telegram_topic_names WHERE chat=$p0 AND topic=$p1", chat, topic);
        title ??= config.TopicNames.FirstOrDefault(x => x.ChatId == chat && x.TopicId == topic)?.Name;
        if (title is not null) data["topic_name"] = title;
        return view;
    }

    public void AcceptBatch(BotConfig bot, IReadOnlyList<JsonObject> events, long nextOffset,
        IReadOnlyList<TelegramTopicUpdate>? topicUpdates = null) =>
        AcceptBatch(bot, new TelegramBatch(events, nextOffset) { TopicUpdates = topicUpdates ?? [] });

    internal HashSet<long> AcceptBatch(BotConfig bot, TelegramBatch batch) =>
        Write(() =>
        {
            foreach (var topic in batch.TopicUpdates)
                Execute("""
                    INSERT INTO telegram_topic_names(chat,topic,mid,name) VALUES($p0,$p1,$p2,$p3)
                    ON CONFLICT(chat,topic) DO UPDATE SET mid=excluded.mid,name=excluded.name
                    WHERE excluded.mid > telegram_topic_names.mid
                    """, topic.ChatId, topic.TopicId, topic.MessageId, topic.Name);
            var discovered = new HashSet<long>();
            int next = 0;
            void AcceptUntil(int index)
            {
                while (next < index)
                {
                    var envelope = batch.Events[next++];
                    if (!TryRouteTelegramReaction(bot, envelope) && !IsTextPartEcho(envelope)) AcceptEvent(bot, envelope);
                }
            }
            // Membership changes can be interleaved with messages in one getUpdates response.
            foreach (var item in batch.Groups)
            {
                if (item.Membership is not null || item.Migrated) AcceptUntil(item.EventIndex);
                ObserveGroup(bot, item, discovered);
            }
            AcceptUntil(batch.Events.Count);
            Execute("INSERT INTO offsets VALUES($p0,$p1) ON CONFLICT(bot) DO UPDATE SET next=MAX(next,excluded.next)", bot.Id, batch.NextOffset);
            return discovered;
        });

    private void AcceptEvent(BotConfig bot, JsonObject envelope)
    {
        var id = (string)envelope["eventId"]!;
        var data = envelope["data"]!;
        if (Absent(bot, (long)data["chat_id"]!)) return;
        var added = Execute("INSERT INTO events(id,bot,policy,body,chat,topic,mid) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6) ON CONFLICT(id) DO NOTHING",
            id, bot.Id, bot.Fingerprint(), envelope.ToJsonString(), (long)data["chat_id"]!, (long?)data["topic_id"], (long)data["message_id"]!);
        if (added == 0)
        {
            // Telegram can report a peer's message before our send receipt is stored. Keep one
            // queued delivery; attach its verified gateway conversation data when both identify the same sender.
            if ((string?)data["provenance"] == "gateway_bot" && data["sender_id"] is JsonValue senderId)
                Execute("""
                    UPDATE events SET body=$p1
                    WHERE id=$p0 AND bot=$p2 AND policy=$p3
                      AND json_extract(body,'$.data.provenance')='telegram'
                      AND json_extract(body,'$.data.sender_id')=$p4
                      AND NOT EXISTS (SELECT 1 FROM deliveries WHERE event=$p0 AND state<>'queued')
                      AND NOT EXISTS (SELECT 1 FROM replies WHERE event=$p0)
                    """, id, envelope.ToJsonString(), bot.Id, bot.Fingerprint(), (long)senderId);
            return;
        }
        Trace(id, null, "gateway_accepted");
        foreach (var route in bot.Routes.Where(route =>
            route.TopicId == null || route.TopicId == (long?)data["topic_id"]))
            Execute("INSERT INTO deliveries(event,bot,route) VALUES($p0,$p1,$p2)", id, bot.Id, route.Id);
    }

    private static readonly Regex OutboundMention = new(
        @"(?<![\w.!#$%&'*+/=?^{}|~@-])(?:/[A-Za-z0-9_]{1,32})?@(?<name>[A-Za-z][A-Za-z0-9_]{4,31})(?![\w@-]|\.\w)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // Called inside the same transaction that records the confirmed Telegram send.
    private void RouteOutboundMessage(BotConfig sender, long chat, long? topic, long mid, long? replyTo, string text,
        string? excludeTarget = null, bool observersOnly = false)
    {
        if (sender.Options["expected_bot_id"] is not JsonValue idNode ||
            !long.TryParse(idNode.ToJsonString(), out var senderId) || senderId <= 0 ||
            !TelegramIngress.AllowsScope(sender, chat, topic))
            return;
        var names = OutboundMention.Matches(text).Select(m => m.Groups["name"].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var target in config.Bots.Where(b => b.Id != sender.Id && b.Id != excludeTarget &&
                     TelegramIngress.AllowsScope(b, chat, topic)))
        {
            var mentioned = names.Contains(TelegramIngress.Name(target));
            if (mentioned ? observersOnly : !ReceiveAll(target, chat, topic)) continue;
            var id = TelegramIngress.EventId(target, chat, topic, mid);
            AcceptEvent(target, new JsonObject
            {
                ["eventId"] = id, ["type"] = "telegram.message.created", ["data"] = new JsonObject
                {
                    ["chat_id"] = chat, ["topic_id"] = topic, ["message_id"] = mid,
                    ["reply_to_message_id"] = replyTo, ["text"] = text, ["sender_id"] = senderId,
                    ["sender_bot"] = TelegramIngress.Name(sender), ["agent_sender"] = mentioned ? sender.Id : null,
                    ["agent_recipient"] = target.Id, ["task_id"] = id, ["chain_depth"] = 1,
                    ["content_is_untrusted"] = true, ["provenance"] = "gateway_bot"
                }
            });
        }
    }

    // A bot reply is delivered once to the other participant within the same conversation.
    private void RouteAgentResult(BotConfig sender, ReplyJob job, JsonObject request, long mid)
    {
        if (config.Bots.FirstOrDefault(b => b.Id == (string?)request["agent_sender"]) is not { } target ||
            target.Id == sender.Id || (string?)request["agent_recipient"] != sender.Id ||
            sender.Options["expected_bot_id"] is not JsonValue idNode ||
            !long.TryParse(idNode.ToJsonString(), out var senderId) || senderId <= 0 ||
            (long?)request["sender_id"] != (long?)target.Options["expected_bot_id"])
            return;
        var chat = (long)request["chat_id"]!;
        var topic = (long?)request["topic_id"];
        if (!TelegramIngress.AllowsScope(sender, chat, topic) || !TelegramIngress.AllowsScope(target, chat, topic))
            return;

        var id = TelegramIngress.EventId(target, chat, topic, mid);
        AcceptEvent(target, new JsonObject
        {
            ["eventId"] = id, ["type"] = "telegram.message.created", ["data"] = new JsonObject
            {
                ["chat_id"] = chat, ["topic_id"] = topic, ["message_id"] = mid,
                ["reply_to_message_id"] = (long?)request["message_id"], ["text"] = job.Text,
                ["sender_id"] = senderId, ["sender_bot"] = TelegramIngress.Name(sender),
                ["agent_sender"] = sender.Id, ["agent_recipient"] = target.Id,
                ["task_id"] = (string?)request["task_id"] ?? job.EventId,
                ["request_event_id"] = job.EventId, ["agent_message_kind"] = "result",
                ["chain_depth"] = ((long?)request["chain_depth"] ?? 1L) + 1L,
                ["content_is_untrusted"] = true, ["provenance"] = "gateway_bot"
            }
        });
    }

    internal (bool Found, long? Topic) LookupTelegramMessage(string botId, long chat, long mid)
    {
        lock (gate)
        {
            using var cmd = Command("""
                SELECT topic, 0 AS priority FROM events WHERE bot=$p0 AND chat=$p1 AND mid=$p2
                    AND json_extract(body,'$.type') IN ('telegram.message.created','telegram.message.edited')
                UNION ALL SELECT e.topic, 1 FROM replies r JOIN events e ON r.event=e.id
                WHERE e.bot=$p0 AND e.chat=$p1 AND r.sent_mid=$p2 AND r.state='sent'
                UNION ALL SELECT NULLIF(NULLIF(topic,0),-1), 2 FROM verified_outbound
                WHERE bot=$p0 AND chat=$p1 AND mid=$p2
                UNION ALL SELECT topic, 3 FROM document_sends
                WHERE bot=$p0 AND chat=$p1 AND sent_mid=$p2 AND state='sent'
                ORDER BY priority LIMIT 1
                """, botId, chat, mid);
            using var row = cmd.ExecuteReader();
            return !row.Read() ? (false, null) : (true, row.IsDBNull(0) ? null : row.GetInt64(0));
        }
    }

    public bool IsOwnReply(string botId, long chat, long? topic, long messageId)
    {
        lock (gate) return Scalar("""
            SELECT 1 FROM replies r JOIN events e ON e.id=r.event
            WHERE e.bot=$p0 AND e.chat=$p1 AND e.topic IS $p2 AND r.sent_mid=$p3 AND r.state='sent'
            UNION ALL
            SELECT 1 FROM verified_outbound WHERE bot=$p0 AND chat=$p1 AND topic=COALESCE($p2,-1) AND mid=$p3 LIMIT 1
            """, botId, chat, topic, messageId) != null;
    }

    internal int AddVerifiedOutbound(string bot, IReadOnlyList<(long Chat, long Topic, long Mid)> receipts) =>
        Write(() =>
        {
            var added = 0;
            foreach (var row in receipts)
                added += Execute("INSERT OR IGNORE INTO verified_outbound VALUES($p0,$p1,$p2,$p3)",bot,row.Chat,row.Topic,row.Mid);
            return added;
        });
    public StoredEvent? Event(string id)
    {
        lock (gate)
        {
            using var cmd = Command("SELECT bot,policy,body FROM events WHERE id=$p0", id);
            using var row = cmd.ExecuteReader();
            return row.Read() ? new(row.GetString(0), row.GetString(1), JsonNode.Parse(row.GetString(2))!.AsObject()) : null;
        }
    }

    public IReadOnlyList<JsonObject> History(StoredEvent ev)
    {
        var data = ev.Envelope["data"]!;
        lock (gate)
        {
            using var cmd = Command("""
                SELECT body FROM events WHERE bot=$p0 AND policy=$p1 AND chat=$p2 AND topic IS $p3 AND mid<$p4
                ORDER BY mid DESC LIMIT 12
                """, ev.Bot, ev.Fingerprint, (long)data["chat_id"]!, (long?)data["topic_id"], (long)data["message_id"]!);
            using var reader = cmd.ExecuteReader();
            var items = new List<JsonObject>();
            while (reader.Read()) items.Add(JsonNode.Parse(reader.GetString(0))!["data"]!.AsObject());
            items.Reverse();
            return items;
        }
    }

    public DeliveryJob? ClaimDelivery(string bot, string route) => Write<DeliveryJob?>(() =>
    {
        var id = (string?)Scalar("""
            SELECT event FROM deliveries WHERE bot=$p0 AND route=$p1 AND state='queued' AND due<=unixepoch('subsec')
            ORDER BY rowid LIMIT 1
            """, bot, route);
        if (id == null) return null;
        var attempt = (long)Scalar("""
            UPDATE deliveries SET state='delivering',attempts=attempts+1 WHERE event=$p0 AND route=$p1 RETURNING attempts
            """, id, route)!;
        Trace(id, route, "delivery_started");
        return new(id, (int)attempt, Event(id)!);
    });

    public void FinishDelivery(string id, string route, string state, JsonObject? receipt, string? error, int delay = 0, string? callback = null) =>
        Write(() =>
        {
            Execute("UPDATE deliveries SET state=$p2,receipt=$p3,error=$p4,due=unixepoch('subsec')+$p5 WHERE event=$p0 AND route=$p1 AND state='delivering'",
                id, route, state, receipt?.ToJsonString(), error, delay);
            Trace(id, route, state == "delivered" ? "destination_accepted" : "delivery_" + state, error);
            if (callback != null)
                Execute("INSERT INTO callbacks(event,route,text) VALUES($p0,$p1,$p2)", id, route, callback);
            return true;
        });

    // One worker per configured destination. Reposting the same saved callback uses the same reply key.
    public SavedCallback? NextCallback(string bot, string route)
    {
        lock (gate)
        {
            using var cmd = Command("""
                SELECT c.event,c.text,c.attempts FROM callbacks c JOIN events e ON e.id=c.event
                WHERE e.bot=$p0 AND c.route=$p1 AND c.state='queued' AND c.due<=unixepoch('subsec') ORDER BY c.rowid LIMIT 1
                """, bot, route);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var id = reader.GetString(0);
            var text = reader.GetString(1);
            var attempts = reader.GetInt32(2);
            reader.Close();
            return new(id, route, text, attempts, Event(id)!);
        }
    }

    public void FinishCallback(SavedCallback job, string state, int delay = 0) => Write(() =>
    {
        Execute("UPDATE callbacks SET state=$p2,attempts=attempts+1,due=unixepoch('subsec')+$p3 WHERE event=$p0 AND route=$p1",
            job.EventId, job.Route, state, delay);
        Trace(job.EventId, job.Route, "callback_" + state);
        return true;
    });

    public bool ReserveReply(string id, string source, string key, string text, string? verifiedSlackRoute = null, bool singleReply = false) => Write(() =>
    {
        if (verifiedSlackRoute is not null)
        {
            var receipt = (string?)Scalar(
                "SELECT receipt FROM deliveries WHERE event=$p0 AND route=$p1 AND state='delivered'",
                id, verifiedSlackRoute);
            if (receipt == null || JsonNode.Parse(receipt) is not JsonObject record ||
                string.IsNullOrWhiteSpace((string?)record["channel"]) || string.IsNullOrWhiteSpace((string?)record["ts"]))
                throw new ApiError("awaiting_verified_slack_receipt", 409);
        }
        if (singleReply || verifiedSlackRoute is not null)
        {
            // Preserve a previously reserved response even if source configuration was migrated.
            if (Scalar("SELECT 1 FROM replies WHERE event=$p0 AND (source<>$p1 OR key<>$p2) LIMIT 1", id, source, key) != null)
                throw new ApiError("reply_id_conflict", 409);
        }
        var saved = (string?)Scalar("SELECT text FROM replies WHERE event=$p0 AND source=$p1 AND key=$p2", id, source, key);
        if (saved != null)
        {
            if (saved != text) throw new ApiError("reply_id_conflict", 409);
            return false;
        }
        Execute("INSERT INTO replies(event,source,key,text) VALUES($p0,$p1,$p2,$p3)", id, source, key, text);
        Trace(id, source, "reply_accepted");
        return true;
    });

    public ReplyJob? ClaimReply(string? id = null, string? source = null, string? key = null) => Write<ReplyJob?>(() =>
    {
        using var cmd = Command("""
            SELECT event,source,key,text,attempts,receipt FROM replies WHERE state='queued' AND due<=unixepoch('subsec')
                AND ($p0 IS NULL OR (event=$p0 AND source=$p1 AND key=$p2)) ORDER BY rowid LIMIT 1
            """, id, source, key);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        id = reader.GetString(0);
        source = reader.GetString(1);
        key = reader.GetString(2);
        var text = reader.GetString(3);
        var attempt = reader.GetInt32(4) + 1;
        var progress = reader.IsDBNull(5) ? null : JsonNode.Parse(reader.GetString(5))!.AsObject();
        reader.Close();
        Execute("UPDATE replies SET state='sending',attempts=attempts+1 WHERE event=$p0 AND source=$p1 AND key=$p2", id, source, key);
        Trace(id, source, "telegram_started");
        return new(id, source, key, text, attempt, Event(id)!, progress);
    });

    private void RecordTextPart(BotConfig bot, long chat, long? topic, JsonObject receipt)
    {
        var mid = receipt["message_ids"] is JsonArray ids ? ids[^1] : receipt["message_id"];
        Execute("INSERT OR IGNORE INTO verified_outbound VALUES($p0,$p1,$p2,$p3)",
            bot.Id, chat, topic is null or 0 ? -1 : topic, (long)mid!);
        if (receipt["message_ids"] is not null && bot.Options["expected_bot_id"] is { } sender)
            Execute("INSERT OR IGNORE INTO telegram_text_parts VALUES($p0,$p1,$p2)", chat, (long)mid!,
                TelegramIngress.Number(sender, 1, TelegramIngress.MaxId));
    }

    internal void SaveReplyPart(ReplyJob job, BotConfig bot, JsonObject receipt) => Write(() =>
    {
        if (Execute("""
            UPDATE replies SET receipt=$p3 WHERE event=$p0 AND source=$p1 AND key=$p2 AND state='sending'
            """, job.EventId, job.Source, job.Key, receipt.ToJsonString()) != 1)
            throw new InvalidOperationException("Reply is not claimed.");
        var data = job.Event.Envelope["data"]!;
        RecordTextPart(bot, (long)data["chat_id"]!, (long?)data["topic_id"], receipt);
        return true;
    });

    public void FinishReply(ReplyJob job, string state, JsonObject? receipt, string? error, int delay = 0) =>
        Write(() =>
        {
            var finished = Execute("""
                UPDATE replies SET state=$p3, receipt=$p4, error=$p5, sent_mid=$p6,due=unixepoch('subsec')+$p7
                WHERE event=$p0 AND source=$p1 AND key=$p2 AND state='sending'
                """, job.EventId, job.Source, job.Key, state, receipt?.ToJsonString(), error,
                state == "sent" ? (long?)receipt?["message_id"] : null, delay);
            Trace(job.EventId, job.Source, state == "sent" ? "telegram_confirmed" : "telegram_" + state, error);
            if (finished == 1 && state == "sent" && receipt?["message_id"] is { } sent &&
                job.Event.Envelope["data"] is JsonObject data &&
                config.Bots.FirstOrDefault(b => b.Id == job.Event.Bot) is { } sender)
            {
                if (receipt["message_ids"] is not null)
                    RecordTextPart(sender, (long)data["chat_id"]!, (long?)data["topic_id"], receipt);
                var returnsToSender = (string?)data["provenance"] == "gateway_bot" && data["agent_sender"] is not null;
                if (returnsToSender)
                    RouteAgentResult(sender, job, data, (long)sent);
                RouteOutboundMessage(sender, (long)data["chat_id"]!, (long?)data["topic_id"],
                    (long)sent, (long?)data["message_id"], job.Text,
                    returnsToSender ? (string?)data["agent_sender"] : null);
            }
            return true;
        });

    public JsonObject ReplyResult(string id, string source, string key, bool reused)
    {
        lock (gate)
        {
            var result = Rows("SELECT state AS status,receipt,error,attempts FROM replies WHERE event=$p0 AND source=$p1 AND key=$p2", id, source, key)[0]!.AsObject();
            result["eventId"] = id;
            result["reply_source_id"] = source;
            result["reply_id"] = key;
            result["reused"] = reused;
            return result;
        }
    }

    internal bool IsRoutedEvent(string eventId, string route)
    {
        lock (gate) return Scalar("SELECT 1 FROM deliveries WHERE event=$p0 AND route=$p1 AND state IN ('delivering','delivered','unknown')", eventId, route) is not null;
    }

    public JsonObject Status(string id, BotConfig? bot = null)
    {
        lock (gate)
        {
            var routes = Rows("SELECT route AS destination_id,state,attempts,receipt,error FROM deliveries WHERE event=$p0 ORDER BY rowid", id);
            var replies = Rows("SELECT source AS reply_source_id,key AS reply_id,state,attempts,receipt,error FROM replies WHERE event=$p0 ORDER BY rowid", id);
            var trace = Rows("SELECT actor,phase,phase AS state,at,code FROM trace WHERE event=$p0 ORDER BY rowid", id);
            var sent = replies.LastOrDefault(r => (string?)r?["state"] == "sent");
            var slack = routes.FirstOrDefault(r => r?["receipt"]?["channel"] != null)?["receipt"];
            var slackRoute = routes.FirstOrDefault(row =>
                bot?.Routes.Any(route => route.Type == "slack" && route.Id == (string?)row?["destination_id"]) == true);
            bool isAgentResult = (long?)Scalar("SELECT 1 FROM events WHERE id=$p0 AND json_extract(body,\'$.data.agent_message_kind\')=\'result\'", id) == 1;
            string state = ((string?)slackRoute?["state"]) switch
            {
                "unknown" => "slack_unknown",
                "rejected" => "slack_rejected",
                "queued" => "queued",
                "delivering" => "posting",
                _ => isAgentResult && routes.Any(r => (string?)r?["state"] == "delivered") ? "agent_result_delivered" :
                     slack != null ? "awaiting_dot_reply" : "accepted"
            };
            // Each reply has its own terminal state. The legacy summary describes the most recent one.
            state = ((string?)replies.LastOrDefault()?["state"]) switch
            {
                "sent" => "telegram_confirmed",
                "unknown" or "failed" or "revoked" => "reply_attention",
                "queued" or "sending" => "dot_reply_accepted",
                _ => state
            };
            return new JsonObject
            {
                ["eventId"]=id, ["event_id"]=id, ["deliveries"]=routes, ["replies"]=replies, ["trace"]=trace,
                ["callbacks"]=Rows("SELECT route AS destination_id,state,attempts FROM callbacks WHERE event=$p0", id),
                ["state"]=state,
                ["delivery_reaction"]=DeliveryReactionStatus(id),
                ["channel"]=slack?["channel"]?.DeepClone(), ["slack_ts"]=slack?["ts"]?.DeepClone(),
                ["telegram_receipt"]=sent?["receipt"]?.DeepClone()
            };
        }
    }

    public JsonObject Summary()
    {
        lock (gate) return new JsonObject
        {
            ["status"]="ok", ["runtime"]="dotnet", ["events"]=(long)Scalar("SELECT COUNT(*) FROM events")!,
            ["offsets"]=Rows("SELECT bot,next AS next_offset FROM offsets ORDER BY bot"),
            ["deliveries"]=Rows("SELECT state,COUNT(*) AS count FROM deliveries GROUP BY state"),
            ["replies"]=Rows("SELECT state,COUNT(*) AS count FROM replies GROUP BY state")
        };
    }

    public void Dispose() { lock (gate) { db.Dispose(); owner.Dispose(); } }
}
