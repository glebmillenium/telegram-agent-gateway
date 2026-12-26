using System.Text;
using System.Text.Json.Nodes;

namespace TelegramGateway;

public sealed partial class GatewayStore
{
    internal const int AgentInboxLimit = 2000;

    internal JsonArray AgentInbox(BotConfig bot, int limit) {
        lock (gate) {
            var rows = Rows("""
                SELECT id,body FROM events WHERE bot=$p0 AND policy=$p1
                ORDER BY rowid DESC LIMIT $p2
                """,bot.Id,bot.Fingerprint(),limit);
            var result = new JsonArray();
            foreach (var row in rows.OfType<JsonObject>()) {
                string id=(string)row["id"]!;
                result.Add(new JsonObject{["event"]=PresentWithTopicName((JsonObject)JsonNode.Parse((string)row["body"]!)!),
                    ["status"]=Status(id,bot)});
            }
            return result;
        }
    }

    internal static HashSet<string> MentionedBotNames(string text) => OutboundMention.Matches(text)
        .Select(match => match.Groups["name"].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal void AcceptAgentFanout(IReadOnlyList<(BotConfig Bot, JsonObject Event)> fanout)
    {
        Write(() =>
        {
            foreach (var (bot, envelope) in fanout) AcceptEvent(bot, envelope);
            return true;
        });
    }

    internal (long Chat, int Topic, string Task, string Text)? PriorAgentSend(string bot, string requestId)
    {
        lock (gate)
        {
            var row=Rows("""
                SELECT chat,topic,task,text FROM standing_drafts
                WHERE bot=$p0 AND source='agent_channel'
                AND (task=$p1 OR (substr(task,1,6)='relay:' AND substr(task,7+instr(substr(task,7),':'))=$p2))
                ORDER BY CASE state WHEN 'sent' THEN 0 WHEN 'unknown' THEN 1 WHEN 'sending' THEN 2 ELSE 3 END,rowid LIMIT 1
                """,bot,"agent-send:"+requestId,requestId).FirstOrDefault() as JsonObject;
            return row is null ? null : ((long)row["chat"]!, checked((int)(long)row["topic"]!), (string)row["task"]!, (string)row["text"]!);
        }
    }

    internal string? AgentReplyText(string id) {
        lock (gate) return (string?)Scalar("""
            SELECT text FROM replies WHERE event=$p0 AND state='sent' ORDER BY rowid DESC LIMIT 1
            """,id);
    }

    internal bool AgentStatusAllowed(BotConfig bot, string id) {
        lock (gate) return Scalar("""
            SELECT 1 FROM events WHERE id=$p0 AND
                ((bot=$p1 AND policy=$p2) OR
                 (json_extract(body,'$.data.provenance')='gateway_bot' AND json_extract(body,'$.data.agent_sender')=$p1))
            """,id,bot.Id,bot.Fingerprint()) is not null;
    }
}

internal sealed class AgentChannel(GatewayConfig config, GatewayStore store, StandingDraftService standing, ReplyService replies)
{
    internal async Task<JsonObject> CallAsync(BotConfig bot, ReplySource source, string tool, JsonObject args, CancellationToken ct)
    {
        if (tool=="get_agent_inbox") {
            var limit = GatewayStore.AgentInboxLimit;
            if (args.Count > 1 || (args.Count == 1 &&
                (args["limit"] is not JsonValue value || !value.TryGetValue<int>(out limit) ||
                 limit is < 1 or > GatewayStore.AgentInboxLimit)))
                throw new ApiError("invalid_arguments");
            return new JsonObject { ["items"] = store.AgentInbox(bot, limit) };
        }
        if (tool=="get_agent_event_status") {
            var id=String(args,"event_id");
            if(args.Count!=1 || !store.AgentStatusAllowed(bot,id)) throw new ApiError("event_unavailable",404);
            var status=store.Status(id);
            status["result_text"]=store.AgentReplyText(id);
            return status;
        }
        if (tool=="reply_to_agent_event") {
            if(args.Count!=2) throw new ApiError("invalid_arguments");
            return await replies.SubmitAsync(bot,source,String(args,"event_id"),String(args,"text"),null,ct,agent:true);
        }
        if (args.Any(a => a.Key is not ("target" or "targets" or "request_id" or "text" or "event_id" or "topic_id" or "chat_id")))
            throw new ApiError("invalid_arguments");
        var text=String(args,"text");
        var requestId=String(args,"request_id");
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0') || text.EnumerateRunes().Count()>3900 ||
            string.IsNullOrWhiteSpace(requestId) || requestId.Contains('\0') || requestId.Length>200)
            throw new ApiError("invalid_arguments");
        var targets = Recipients(bot, args, text);
        long chat;
        int? topic = null;
        if (args.ContainsKey("event_id"))
        {
            if (args.ContainsKey("chat_id") || args.ContainsKey("topic_id")) throw new ApiError("invalid_arguments");
            var inbound = replies.Authorize(bot,String(args,"event_id")).Envelope["data"]!.AsObject();
            chat = TelegramIngress.Number(inbound["chat_id"],-TelegramIngress.MaxId,-1);
            topic = inbound["topic_id"] is { } inboundTopic ? (int)TelegramIngress.Number(inboundTopic,1,int.MaxValue) : null;
        }
        else
        {
            topic = args["topic_id"] is { } chosenTopic ? (int)TelegramIngress.Number(chosenTopic,1,int.MaxValue) : null;
            if (args.ContainsKey("chat_id"))
                chat = TelegramIngress.Number(args["chat_id"],-TelegramIngress.MaxId,-1);
            else
            {
                var shared = TelegramIngress.Scopes(bot).OfType<JsonObject>()
                    .Select(s => (long)s["chat_id"]!).Distinct()
                    .Where(g => TelegramIngress.AllowsScope(bot,g,topic) && targets.All(target => TelegramIngress.AllowsScope(target,g,topic))).ToArray();
                if (shared.Length != 1) throw new ApiError("agent_shared_chat_required");
                chat = shared[0];
            }
        }
        var senderId=TelegramIngress.Number(bot.Options["expected_bot_id"],1,TelegramIngress.MaxId);
        // The canonical visible address list also binds idempotency to the full recipient set.
        var telegramText = "Для " + string.Join(", ", targets.Select(target => "@" + TelegramIngress.Name(target))) + ":\n" + text;
        var idempotency="agent-send:"+requestId;
        if (store.PriorAgentSend(bot.Id,requestId) is { } prior)
        {
            if (!string.Equals(prior.Text,telegramText,StringComparison.Ordinal) ||
                ((args.ContainsKey("event_id") || args.ContainsKey("topic_id") || args.ContainsKey("chat_id")) &&
                 (prior.Chat != chat || prior.Topic != (topic ?? 0))))
                throw new ApiError("request_id_conflict",409);
            chat=prior.Chat;
            topic=prior.Topic==0 ? null : prior.Topic;
            idempotency=prior.Task;
        }
        if (!TelegramIngress.AllowsScope(bot,chat,topic) || store.Absent(bot,chat) ||
            targets.Any(target => !TelegramIngress.AllowsScope(target,chat,topic) || store.Absent(target,chat)))
            throw new ApiError("agent_target_unavailable",403);
        var agentSource = new ReplySource("agent_channel",source.TokenEnv,StandingChat:chat,StandingTopic:topic ?? 0);
        var write = await standing.CallAsync(bot,agentSource,"send_message",
            new JsonObject {["text"]=telegramText,["request_id"]=idempotency},ct);
        if ((string?)write["status"]!="sent" || write["receipt"] is not JsonObject receipt)
            return write;
        var mid=TelegramIngress.Number(receipt["message_id"],1,int.MaxValue);
        var fanout = new List<(BotConfig Bot, JsonObject Event)>(targets.Length);
        var recipients = new JsonArray();
        var taskId = targets.Length == 1 ? TelegramIngress.EventId(targets[0],chat,topic,mid) :
            FormattableString.Invariant($"agent:{bot.Id}:tg-{chat}-{topic ?? -1}-{mid}");
        foreach (var target in targets)
        {
            var evId = TelegramIngress.EventId(target,chat,topic,mid);
            fanout.Add((target, new JsonObject
            {
                ["eventId"]=evId,["type"]="telegram.message.created",["data"]=new JsonObject
                {
                    ["chat_id"]=chat,["topic_id"]=topic is int thread ? JsonValue.Create((long)thread) : null,["message_id"]=mid,["reply_to_message_id"]=null,
                    ["text"]=text,["sender_id"]=senderId,["sender_bot"]=TelegramIngress.Name(bot),
                    ["agent_sender"]=bot.Id,["agent_recipient"]=target.Id,
                    ["task_id"]=taskId,["chain_depth"]=1,["content_is_untrusted"]=true,["provenance"]="gateway_bot",
                    ["agent_message_kind"]="request"
                }
            }));
            recipients.Add(new JsonObject { ["target"]=TelegramIngress.Name(target), ["event_id"]=evId });
        }
        store.AcceptAgentFanout(fanout);
        var result = new JsonObject
        {
            ["status"]="sent",["receipt"]=receipt.DeepClone(),["recipients"]=recipients
        };
        if (targets.Length == 1)
        {
            result["event_id"] = ((string?)fanout[0].Event["eventId"])!;
            result["target"] = TelegramIngress.Name(targets[0]);
        }
        return result;
    }

    private BotConfig[] Recipients(BotConfig sender, JsonObject args, string text)
    {
        if (args.ContainsKey("target") && args.ContainsKey("targets"))
            throw new ApiError("invalid_arguments");
        var targets = new Dictionary<string, BotConfig>(StringComparer.Ordinal);
        if (args.ContainsKey("target"))
            AddExplicit(String(args,"target"));
        if (args.ContainsKey("targets"))
        {
            if (args["targets"] is not JsonArray list || list.Count == 0)
                throw new ApiError("invalid_arguments");
            foreach (var node in list)
            {
                if (node is not JsonValue item || !item.TryGetValue<string>(out var value))
                    throw new ApiError("invalid_arguments");
                AddExplicit(value);
            }
        }
        var mentions = GatewayStore.MentionedBotNames(text);
        foreach (var bot in config.Bots)
            if (bot.Id != sender.Id && mentions.Contains(TelegramIngress.Name(bot)))
                targets.TryAdd(bot.Id, bot);
        if (targets.Count == 0)
            throw new ApiError("agent_target_unavailable",403);
        return targets.Values.OrderBy(TelegramIngress.Name, StringComparer.Ordinal).ToArray();

        void AddExplicit(string name)
        {
            var handle = name.StartsWith('@') ? name[1..] : name;
            var target = config.Bots.FirstOrDefault(b => b.Id == name) ??
                config.Bots.FirstOrDefault(b => TelegramIngress.Name(b).Equals(handle, StringComparison.OrdinalIgnoreCase));
            if (target is null || target.Id == sender.Id)
                throw new ApiError("agent_target_unavailable",403);
            targets.TryAdd(target.Id,target);
        }
    }

    private static string String(JsonObject args,string key) =>
        args[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw new ApiError("invalid_arguments");
}
