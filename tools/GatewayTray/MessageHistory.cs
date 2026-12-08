using Microsoft.Data.Sqlite;

namespace GatewayTray;

internal sealed record HistoryRow(long At, string Direction, string Bot, string From, string To,
    long Chat, long? Topic, long? MessageId, string Text, string State, string Attachments);

internal static class MessageHistory
{
    internal const int PageSize = 100;

    // The operational journal already contains the message bodies and receipts.
    // Open read-only, without touching delivery state or making another copy of content.
    internal static IReadOnlyList<HistoryRow> Read(string path, string bot, string direction, int page, CancellationToken ct)
    {
        if (!File.Exists(path)) return [];
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH received AS (
                SELECT event,MIN(at) AS at FROM trace
                WHERE phase='gateway_accepted' AND at >= $cut
                GROUP BY event
            ), reply_times AS (
                SELECT event,actor,MIN(at) AS at FROM trace
                WHERE phase='reply_accepted' AND at >= $cut
                GROUP BY event,actor
            ), history AS (
                SELECT a.at,'in' AS direction,e.bot,
                    COALESCE(json_extract(e.body,'$.data.agent_sender'),json_extract(e.body,'$.data.sender_bot'),
                        CAST(json_extract(e.body,'$.data.sender_id') AS TEXT),'') AS origin,
                    e.bot AS destination,e.chat,e.topic,e.mid AS message_id,
                    COALESCE(json_extract(e.body,'$.data.text'),'') AS body,
                    COALESCE((SELECT group_concat(route||': '||state||coalesce(' ('||error||')',''),'; ')
                        FROM (SELECT route,state,error FROM deliveries WHERE event=e.id ORDER BY route)), 'accepted') AS state,
                    COALESCE((SELECT group_concat(
                        COALESCE(json_extract(value,'$.file_name'),json_extract(value,'$.kind'),'file')||
                        COALESCE(' / '||json_extract(value,'$.mime_type'),'')||
                        COALESCE(' / '||json_extract(value,'$.file_size')||' B','')||
                        COALESCE(' / ID: '||json_extract(value,'$.file_id'),''), char(10))
                        FROM json_each(e.body,'$.data.attachments')),'') AS attachments,
                    e.id AS stable_id
                FROM received a JOIN events e ON e.id=a.event
                WHERE ($bot='' OR e.bot=$bot) AND ($dir='' OR $dir='in')
                UNION ALL
                SELECT a.at,'out',e.bot,e.bot,
                    COALESCE(json_extract(e.body,'$.data.agent_sender'),json_extract(e.body,'$.data.sender_bot'),
                        CAST(json_extract(e.body,'$.data.sender_id') AS TEXT),''),
                    e.chat,e.topic,r.sent_mid,r.text,r.state||coalesce(' ('||r.error||')',''),'',
                    json_array(r.event,r.source,r.key)
                FROM reply_times a JOIN replies r ON r.event=a.event AND r.source=a.actor
                JOIN events e ON e.id=r.event
                WHERE ($bot='' OR e.bot=$bot) AND ($dir='' OR $dir='out')
                UNION ALL
                SELECT d.started,'out',d.bot,d.bot,
                    CASE WHEN d.source='agent_channel' AND substr(d.text,1,6)='Для @' AND instr(d.text,char(10))>7
                         THEN substr(d.text,5,instr(d.text,char(10))-6) ELSE 'Telegram' END,
                    d.chat,CASE WHEN d.topic>0 THEN d.topic END,
                    json_extract(d.receipt,'$.message_id'),d.text,d.state,'',d.id
                FROM standing_drafts d
                WHERE d.started >= $cut AND ($bot='' OR d.bot=$bot) AND ($dir='' OR $dir='out')
            )
            SELECT at,direction,bot,origin,destination,chat,topic,message_id,body,state,attachments
            FROM history ORDER BY at DESC,direction,stable_id LIMIT $limit OFFSET $offset
            """;
        cmd.Parameters.AddWithValue("$cut", DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$bot", bot);
        cmd.Parameters.AddWithValue("$dir", direction);
        cmd.Parameters.AddWithValue("$limit", PageSize + 1);
        cmd.Parameters.AddWithValue("$offset", checked(page * PageSize));
        using var row = cmd.ExecuteReader();
        var result = new List<HistoryRow>();
        while (row.Read())
        {
            ct.ThrowIfCancellationRequested();
            result.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3),
                row.GetString(4), row.GetInt64(5), row.IsDBNull(6) ? null : row.GetInt64(6),
                row.IsDBNull(7) ? null : row.GetInt64(7), row.GetString(8), row.GetString(9), row.GetString(10)));
        }
        return result;
    }
}
