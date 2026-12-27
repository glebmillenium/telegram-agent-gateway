using Microsoft.Data.Sqlite;

namespace GatewayTray;

internal sealed record HistoryRow(long At, string Direction, string Bot, string From, string To,
    long Chat, long? Topic, long? MessageId, long? ReplyToId, string Text, string State, string Attachments,
    string Attention, int? Attempts, string Kind, string? EventId);

internal static class MessageHistory
{
    internal const int PageSize = 100;

    // The operational journal already contains the message bodies and receipts.
    // Open read-only, without touching delivery state or making another copy of content.
    internal static IReadOnlyList<HistoryRow> Read(string path, string bot, string direction, bool errorsOnly, int page, CancellationToken ct)
    {
        if (!File.Exists(path)) return [];
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var schema = db.CreateCommand();
        schema.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='document_sends'";
        var hasDocuments = schema.ExecuteScalar() is not null;
        schema.CommandText = "SELECT 1 FROM pragma_table_info('document_sends') WHERE name='media_kind'";
        var hasVisual = hasDocuments && schema.ExecuteScalar() is not null;
        var kind = hasVisual ? "d.media_kind" : "'document'";
        var documentRows = !hasDocuments ? "" : $$"""
                UNION ALL
                SELECT d.started*1000,'out',d.bot,d.bot,'Telegram',d.chat,d.topic,d.sent_mid,d.parent,d.caption,
                    d.state||coalesce(' ('||d.error||')',''),
                    CASE WHEN d.state='failed' THEN 'error' WHEN d.state='unknown' THEN 'unknown' ELSE '' END,
                    1,CASE WHEN {{kind}}='emoji' THEN '' ELSE d.filename||' / '||d.bytes||' B' END,
                    'telegram.'||{{kind}},json_array(d.bot,d.source,d.request),d.event
                FROM document_sends d
                WHERE d.started >= $cut AND ($bot='' OR d.bot=$bot) AND ($dir='' OR $dir='out')
            """;
        schema.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='routed_event_reads'";
        var readRows = schema.ExecuteScalar() is null ? "" : """
                UNION ALL
                SELECT a.at_ms,'read',e.bot,e.bot,a.source,e.chat,e.topic,e.mid,
                    json_extract(e.body,'$.data.reply_to_message_id'),a.returned_text,
                    'event_body_served','',NULL,'','',printf('read:%020d',a.rowid),e.id
                FROM routed_event_reads a JOIN events e ON e.id=a.event
                WHERE a.at_ms >= $cut*1000 AND ($bot='' OR e.bot=$bot) AND ($dir='' OR $dir='read')
            """;
        using var cmd = db.CreateCommand();
        cmd.CommandText = $$"""
            WITH received AS (
                SELECT event,MIN(at) AS at FROM trace
                WHERE phase='gateway_accepted' AND at >= $cut
                GROUP BY event
            ), reply_times AS (
                SELECT event,actor,MIN(at) AS at FROM trace
                WHERE phase='reply_accepted' AND at >= $cut
                GROUP BY event,actor
            ), history AS (
                SELECT a.at*1000 AS at,'in' AS direction,e.bot,
                    COALESCE(json_extract(e.body,'$.data.agent_sender'),json_extract(e.body,'$.data.sender_bot'),
                        CAST(json_extract(e.body,'$.data.sender_id') AS TEXT),'') AS origin,
                    e.bot AS destination,e.chat,e.topic,e.mid AS message_id,
                    json_extract(e.body,'$.data.reply_to_message_id') AS reply_to_id,
                    CASE WHEN json_extract(e.body,'$.data.notification_only')=1 THEN json_extract(e.body,'$.data.text')
                        WHEN json_extract(e.body,'$.type')='telegram.message.reaction' THEN
                            'Было: '||COALESCE((SELECT group_concat(COALESCE(json_extract(value,'$.emoji'),json_extract(value,'$.type')), ', ')
                                FROM json_each(e.body,'$.data.old_reaction')), '—')
                            ||' · Стало: '||COALESCE((SELECT group_concat(COALESCE(json_extract(value,'$.emoji'),json_extract(value,'$.type')), ', ')
                                FROM json_each(e.body,'$.data.new_reaction')), '—')
                        WHEN json_extract(e.body,'$.type')='telegram.message.reaction_count' THEN
                            COALESCE((SELECT group_concat(COALESCE(json_extract(value,'$.type.emoji'),json_extract(value,'$.type.type'))
                                ||' × '||json_extract(value,'$.total_count'), ', ') FROM json_each(e.body,'$.data.reactions')), '—')
                        ELSE COALESCE(json_extract(e.body,'$.data.text'),'') END AS body,
                    COALESCE((SELECT group_concat(route||': '||state||coalesce(' ('||error||')',''),'; ')
                        FROM (SELECT route,state,error FROM deliveries WHERE event=e.id ORDER BY route)), 'accepted') AS state,
                    CASE WHEN EXISTS(SELECT 1 FROM deliveries WHERE event=e.id AND state IN ('rejected','failed','revoked','attention')) THEN 'error'
                         WHEN EXISTS(SELECT 1 FROM deliveries WHERE event=e.id AND state='unknown') THEN 'unknown'
                         ELSE '' END AS attention,
                    COALESCE((SELECT MAX(attempts) FROM deliveries WHERE event=e.id),0) AS attempts,
                    COALESCE((SELECT group_concat(
                        COALESCE(json_extract(value,'$.file_name'),json_extract(value,'$.kind'),'file')||
                        COALESCE(' / '||json_extract(value,'$.mime_type'),'')||
                        COALESCE(' / '||json_extract(value,'$.file_size')||' B','')||
                        COALESCE(' / ID: '||json_extract(value,'$.file_id'),''), char(10))
                        FROM json_each(e.body,'$.data.attachments')),'') AS attachments,
                    COALESCE(json_extract(e.body,'$.type'),'') AS kind,e.id AS stable_id,e.id AS event_id
                FROM received a JOIN events e ON e.id=a.event
                WHERE ($bot='' OR e.bot=$bot) AND ($dir='' OR $dir='in')
                UNION ALL
                SELECT a.at*1000,'out',e.bot,e.bot,
                    COALESCE(json_extract(e.body,'$.data.agent_sender'),json_extract(e.body,'$.data.sender_bot'),
                        CAST(json_extract(e.body,'$.data.sender_id') AS TEXT),''),
                    e.chat,e.topic,r.sent_mid,e.mid,r.text,r.state||coalesce(' ('||r.error||')',''),
                    CASE WHEN r.state IN ('rejected','failed','revoked','attention') THEN 'error'
                         WHEN r.state='unknown' THEN 'unknown' ELSE '' END,r.attempts,'','',
                    json_array(r.event,r.source,r.key),e.id
                FROM reply_times a JOIN replies r ON r.event=a.event AND r.source=a.actor
                JOIN events e ON e.id=r.event
                WHERE ($bot='' OR e.bot=$bot) AND ($dir='' OR $dir='out')
                UNION ALL
                SELECT d.started*1000,'out',d.bot,d.bot,
                    CASE WHEN d.source='agent_channel' AND substr(d.text,1,6)='Для @' AND instr(d.text,char(10))>7
                         THEN substr(d.text,5,instr(d.text,char(10))-6) ELSE 'Telegram' END,
                    d.chat,CASE WHEN d.topic>0 THEN d.topic END,
                    json_extract(d.receipt,'$.message_id'),NULL,d.text,
                    CASE WHEN d.state='failed' THEN 'failed (telegram_send_rejected)' ELSE d.state END,
                    CASE WHEN d.state IN ('rejected','failed','revoked','attention') THEN 'error'
                         WHEN d.state='unknown' THEN 'unknown' ELSE '' END,NULL,'','',d.id,NULL
                FROM standing_drafts d
                WHERE d.started >= $cut AND ($bot='' OR d.bot=$bot) AND ($dir='' OR $dir='out')
                UNION ALL
                SELECT t.at*1000,'ref',e.bot,e.bot,'Slack',e.chat,e.topic,e.mid,NULL,e.id,
                    'slack_reference_sent','',NULL,'','',printf('ref:%020d',t.rowid),e.id
                FROM trace t JOIN events e ON e.id=t.event
                JOIN deliveries d ON d.event=e.id AND d.route=t.actor
                WHERE t.phase='destination_accepted' AND t.at >= $cut
                    AND json_extract(d.receipt,'$.payload_kind')='gateway.event.ref.v1'
                    AND ($bot='' OR e.bot=$bot) AND ($dir='' OR $dir='ref')
                {{documentRows}}
                {{readRows}}
            )
            SELECT at,direction,bot,origin,destination,chat,topic,message_id,reply_to_id,body,state,attachments,attention,attempts,kind,event_id
            FROM history WHERE $errors=0 OR attention<>''
            ORDER BY at DESC,direction,stable_id LIMIT $limit OFFSET $offset
            """;
        cmd.Parameters.AddWithValue("$cut", DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$bot", bot);
        cmd.Parameters.AddWithValue("$dir", direction);
        cmd.Parameters.AddWithValue("$errors", errorsOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$limit", PageSize + 1);
        cmd.Parameters.AddWithValue("$offset", checked(page * PageSize));
        using var row = cmd.ExecuteReader();
        var result = new List<HistoryRow>();
        while (row.Read())
        {
            ct.ThrowIfCancellationRequested();
            result.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3),
                row.GetString(4), row.GetInt64(5), row.IsDBNull(6) ? null : row.GetInt64(6),
                row.IsDBNull(7) ? null : row.GetInt64(7), row.IsDBNull(8) ? null : row.GetInt64(8),
                row.GetString(9), row.GetString(10), row.GetString(11), row.GetString(12),
                row.IsDBNull(13) ? null : row.GetInt32(13), row.GetString(14), row.IsDBNull(15) ? null : row.GetString(15)));
        }
        return result;
    }
}
