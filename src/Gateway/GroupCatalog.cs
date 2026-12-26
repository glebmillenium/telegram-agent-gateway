using System.Text.Json.Nodes;

namespace TelegramGateway;

internal sealed record GroupEntry(long Chat, long? Topic, string Title, string State, long? Seen);
internal sealed record GroupBot(BotConfig Bot, string? Status, long? Checked, bool Pending, bool Allowed, bool All);

public sealed partial class GatewayStore
{
    // Null topics are the group's unthreaded messages, never a wildcard.
    private readonly HashSet<(string Bot, long Chat, long Topic)> subscriptions = [];
    private readonly Dictionary<(string Bot, long Chat), string> membership = [];
    private readonly HashSet<long> migrated = [];

    private static string Account(BotConfig bot) => $"{bot.Id}:{bot.Options["expected_bot_id"] ?? TelegramIngress.Name(bot)}";

    private void InitializeGroups()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS telegram_groups(
                chat INTEGER PRIMARY KEY, type TEXT, title TEXT, state TEXT NOT NULL DEFAULT 'active', seen INTEGER);
            CREATE TABLE IF NOT EXISTS telegram_topics(
                chat INTEGER NOT NULL, topic INTEGER NOT NULL, name TEXT, name_mid INTEGER DEFAULT 0,
                state TEXT DEFAULT 'active', state_mid INTEGER DEFAULT 0, seen INTEGER, PRIMARY KEY(chat,topic));
            CREATE TABLE IF NOT EXISTS telegram_members(
                chat INTEGER NOT NULL, bot TEXT NOT NULL, status TEXT, checked INTEGER, pending INTEGER NOT NULL,
                PRIMARY KEY(chat,bot));
            CREATE TABLE IF NOT EXISTS telegram_receive_all(
                bot TEXT NOT NULL, chat INTEGER NOT NULL, topic INTEGER NOT NULL, PRIMARY KEY(bot,chat,topic));
            INSERT OR IGNORE INTO telegram_groups(chat) SELECT DISTINCT chat FROM events WHERE NOT EXISTS(SELECT 1 FROM telegram_groups);
            INSERT OR IGNORE INTO telegram_topics(chat,topic) SELECT DISTINCT chat,topic FROM events
                WHERE topic IS NOT NULL AND NOT EXISTS(SELECT 1 FROM telegram_topics);
            INSERT OR IGNORE INTO telegram_groups(chat) SELECT DISTINCT chat FROM telegram_topic_names;
            INSERT OR IGNORE INTO telegram_topics(chat,topic) SELECT chat,topic FROM telegram_topic_names;
            """);
        foreach (var scope in config.Bots.SelectMany(bot => TelegramIngress.Scopes(bot).OfType<JsonObject>()))
        {
            var chat = TelegramIngress.Number(scope["chat_id"], -TelegramIngress.MaxId, -1);
            Execute("INSERT OR IGNORE INTO telegram_groups(chat) VALUES($p0)", chat);
            if (scope["topic_id"] is { } topic)
                Execute("INSERT OR IGNORE INTO telegram_topics(chat,topic) VALUES($p0,$p1)", chat, TelegramIngress.Number(topic, 1, int.MaxValue));
        }
        foreach (var topic in config.TopicNames)
            Execute("INSERT OR IGNORE INTO telegram_topics(chat,topic) VALUES($p0,$p1)", topic.ChatId, topic.TopicId);
        foreach (var row in Rows("SELECT chat FROM telegram_groups WHERE state='migrated'").OfType<JsonObject>())
            migrated.Add((long)row["chat"]!);
        foreach (var bot in config.Bots)
        {
            var key = Account(bot);
            foreach (var row in Rows("SELECT chat,status FROM telegram_members WHERE bot=$p0 AND status IS NOT NULL", key).OfType<JsonObject>())
                membership[(bot.Id, (long)row["chat"]!)] = (string)row["status"]!;
            foreach (var row in Rows("SELECT chat,topic FROM telegram_receive_all WHERE bot=$p0", key).OfType<JsonObject>())
                subscriptions.Add((bot.Id, (long)row["chat"]!, (long)row["topic"]!));
        }
    }

    private void ObserveGroup(BotConfig bot, GroupObservation item, HashSet<long> discovered)
    {
        var chat = item.Chat;
        if (Execute("UPDATE telegram_groups SET type=$p1,title=coalesce($p2,title),seen=unixepoch() WHERE chat=$p0",
            chat, item.Type, item.Title) == 0)
        {
            Execute("INSERT INTO telegram_groups(chat,type,title,seen) VALUES($p0,$p1,$p2,unixepoch())",
                chat, item.Type, item.Title);
            discovered.Add(chat);
        }
        if (item.Migrated)
        {
            Execute("UPDATE telegram_groups SET state='migrated' WHERE chat=$p0", chat);
            migrated.Add(chat);
            discovered.Remove(chat);
        }
        if (item.Membership is { } status)
            SaveMember(bot, chat, status, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (item.Topic is not { } topic) return;
        if (Execute("UPDATE telegram_topics SET seen=unixepoch() WHERE chat=$p0 AND topic=$p1", chat, topic) == 0)
        {
            Execute("INSERT INTO telegram_topics(chat,topic,seen) VALUES($p0,$p1,unixepoch())", chat, topic);
            discovered.Add(chat);
        }
        if (item.TopicName is not null)
            Execute("UPDATE telegram_topics SET name=$p2,name_mid=$p3 WHERE chat=$p0 AND topic=$p1 AND name_mid<$p3",
                chat, topic, item.TopicName, item.MessageId);
        if (item.TopicState is not null)
            Execute("UPDATE telegram_topics SET state=$p2,state_mid=$p3 WHERE chat=$p0 AND topic=$p1 AND state_mid<$p3",
                chat, topic, item.TopicState, item.MessageId);
    }

    internal void RecordMember(BotConfig bot, long chat, string? status, long started, JsonNode? info = null)
    {
        lock (gate)
        {
            if (info is not null)
                Execute("UPDATE telegram_groups SET type=$p1,title=coalesce($p2,title),seen=unixepoch() WHERE chat=$p0",
                    chat, (string?)info["type"], (string?)info["title"]);
            SaveMember(bot, chat, status, started);
        }
    }

    private void SaveMember(BotConfig bot, long chat, string? status, long started)
    {
        // A failed probe leaves the last confirmed membership in effect.
        if (Execute("""
            INSERT INTO telegram_members(chat,bot,status,checked,pending) VALUES($p0,$p1,$p2,$p3,$p2 IS NULL)
            ON CONFLICT(chat,bot) DO UPDATE SET status=coalesce(excluded.status,status),
                checked=excluded.checked,pending=excluded.pending WHERE excluded.checked>=checked
            """, chat, Account(bot), status, started) == 0 || status is null) return;
        membership[(bot.Id, chat)] = status;
        var state = config.Bots.All(b => Absent(b, chat)) ? "unavailable" : "active";
        Execute("UPDATE telegram_groups SET state=$p1 WHERE chat=$p0 AND state<>'migrated' AND state<>$p1", chat, state);
    }

    internal bool Absent(BotConfig bot, long chat)
    {
        lock (gate) return migrated.Contains(chat) || membership.GetValueOrDefault((bot.Id, chat)) is "left" or "kicked";
    }

    internal bool ReceiveAll(BotConfig bot, long chat, long? topic)
    {
        // AcceptEvent applies membership at this message's position in the batch.
        lock (gate) return subscriptions.Contains((bot.Id, chat, topic ?? 0));
    }

    internal void SetReceiveAll(BotConfig bot, long chat, long? topic, bool enabled)
    {
        lock (gate)
        {
            var key = (bot.Id, chat, topic ?? 0);
            if (enabled)
            {
                if (!TelegramIngress.AllowsScope(bot, chat, topic) || Absent(bot, chat) || !membership.ContainsKey((bot.Id, chat))) return;
                Execute("INSERT OR IGNORE INTO telegram_receive_all VALUES($p0,$p1,$p2)", Account(bot), chat, topic ?? 0);
                subscriptions.Add(key);
            }
            else
            {
                Execute("DELETE FROM telegram_receive_all WHERE bot=$p0 AND chat=$p1 AND topic=$p2", Account(bot), chat, topic ?? 0);
                subscriptions.Remove(key);
            }
        }
    }

    internal long[] GroupChats()
    {
        lock (gate) return Rows("SELECT chat FROM telegram_groups WHERE state<>'migrated'").OfType<JsonObject>()
            .Select(row => (long)row["chat"]!).ToArray();
    }

    internal GroupEntry[] Groups()
    {
        lock (gate) return Rows("""
            SELECT chat,NULL AS topic,title,state,seen FROM telegram_groups WHERE state<>'migrated'
            UNION ALL
            SELECT t.chat,t.topic,coalesce(t.name,n.name),
                CASE WHEN g.state='unavailable' THEN g.state ELSE t.state END,t.seen
            FROM telegram_topics t JOIN telegram_groups g USING(chat)
            LEFT JOIN telegram_topic_names n USING(chat,topic) WHERE g.state<>'migrated'
            ORDER BY chat,topic
            """).OfType<JsonObject>().Select(row =>
            {
                var chat = (long)row["chat"]!;
                var topic = (long?)row["topic"];
                var title = (string?)row["title"] ?? config.TopicNames.FirstOrDefault(x => x.ChatId == chat && x.TopicId == topic)?.Name;
                return new GroupEntry(chat, topic, title ?? (topic is null ? $"Группа {chat}" : $"Тема {topic}"),
                    (string)row["state"]!, (long?)row["seen"]);
            }).ToArray();
    }

    internal GroupBot[] GroupBots(long chat, long? topic)
    {
        lock (gate) return config.Bots.Select(bot =>
        {
            var row = Rows("SELECT status,checked,pending FROM telegram_members WHERE bot=$p0 AND chat=$p1", Account(bot), chat).FirstOrDefault();
            return new GroupBot(bot, (string?)row?["status"], (long?)row?["checked"], (long?)row?["pending"] == 1,
                TelegramIngress.AllowsScope(bot, chat, topic), subscriptions.Contains((bot.Id, chat, topic ?? 0)));
        }).ToArray();
    }
}
