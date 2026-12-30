using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

internal sealed record StandingDraft(string Id, long Chat, int Topic, string Text, string State, long Expiry, string? Receipt);

public sealed partial class GatewayStore
{
    internal StandingDraft? FindStanding(BotConfig bot, ReplySource source, string id)
    {
        lock (gate)
        {
            using var cmd = Command("""
              SELECT id,chat,topic,text,state,expiry,receipt FROM standing_drafts
              WHERE id=$p0 AND bot=$p1 AND (source=$p2 AND policy=$p3 OR $p6=1) AND chat=$p4 AND topic=$p5
              """,id,bot.Id,source.Id,bot.Fingerprint(),source.StandingChat,source.StandingTopic,source.DirectReply ? 1 : 0);
            using var row = cmd.ExecuteReader();
            return row.Read() ? new(row.GetString(0),row.GetInt64(1),row.GetInt32(2),row.GetString(3),
                row.GetString(4),row.GetInt64(5),row.IsDBNull(6)? null : row.GetString(6)) : null;
        }
    }

    internal StandingDraft CreateStanding(BotConfig bot, ReplySource source, string text, string task, bool direct = false)
    {
        return Write(() =>
        {
            var digest = Hash.Of(new JsonArray(JsonValue.Create(source.StandingChat), JsonValue.Create(source.StandingTopic),
                JsonValue.Create(task), JsonValue.Create(text)).ToJsonString());
            if (direct) digest = Hash.Of("direct-send:" + task);
            var id = Guid.NewGuid().ToString("N");
            Execute("""
              INSERT INTO standing_drafts(id,bot,source,policy,chat,topic,text,task,digest,state,expiry)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,'pending',unixepoch()+900)
              ON CONFLICT(bot,source,policy,digest) DO NOTHING
              """,id,bot.Id,source.Id,bot.Fingerprint(),source.StandingChat,source.StandingTopic,text,task,digest);
            var saved = (string)Scalar("SELECT id FROM standing_drafts WHERE bot=$p0 AND (source=$p1 AND policy=$p2 OR ($p4=1 AND chat=$p5 AND topic=$p6)) AND digest=$p3 ORDER BY CASE state WHEN 'sent' THEN 0 WHEN 'unknown' THEN 1 WHEN 'sending' THEN 2 ELSE 3 END, rowid LIMIT 1",
                bot.Id,source.Id,bot.Fingerprint(),digest,source.DirectReply ? 1 : 0,source.StandingChat,source.StandingTopic)!;
            var result = FindStanding(bot,source,saved) ?? throw new ApiError("request_id_conflict",409);
            if (direct && !string.Equals(result.Text,text,StringComparison.Ordinal))
                throw new ApiError("request_id_conflict",409);
            return result;
        });
    }

    internal StandingDraft? ClaimStanding(BotConfig bot, ReplySource source, string id)
    {
        return Write(() =>
        {
            var draft = FindStanding(bot,source,id) ?? throw new ApiError("draft_unavailable",404);
            if (draft.State != "pending") return null;
            if (draft.Expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new ApiError("draft_expired",409);
            // Delivery uncertainty belongs to this draft, not to other requests from the bot.
            if ((long)Scalar("SELECT COUNT(*) FROM standing_drafts WHERE bot=$p0 AND started>unixepoch()-60",bot.Id)! >= 10)
                throw new ApiError("send_rate_limited",429);
            return Execute("UPDATE standing_drafts SET state='sending',started=unixepoch() WHERE id=$p0 AND state='pending'",id) == 1
                ? draft : null;
        });
    }

    internal void SaveStandingPart(BotConfig bot, StandingDraft draft, JsonObject receipt) => Write(() =>
    {
        if (Execute("UPDATE standing_drafts SET receipt=$p1 WHERE id=$p0 AND state='sending'",
                draft.Id, receipt.ToJsonString()) != 1)
            throw new InvalidOperationException("Draft is not claimed.");
        RecordTextPart(bot, draft.Chat, draft.Topic, receipt);
        return true;
    });

    internal void FinishStanding(BotConfig bot, ReplySource source, StandingDraft draft, string state, JsonObject? receipt) => Write(() =>
    {
        var count = Execute("UPDATE standing_drafts SET state=$p1,receipt=$p2 WHERE id=$p0 AND state='sending'",
            draft.Id,state,receipt?.ToJsonString());
        if (count != 1) throw new InvalidOperationException("Draft is not claimed.");
        if (state=="sent" && receipt is not null)
        {
            var message = TelegramIngress.Number(receipt["message_id"],1,int.MaxValue);
            RecordTextPart(bot, draft.Chat, draft.Topic, receipt);
            // send_agent_message creates its own request events for the named recipients.
            RouteOutboundMessage(bot, draft.Chat, draft.Topic == 0 ? null : draft.Topic, message, null, draft.Text,
                observersOnly: source.Id == "agent_channel");
        }
        return count;
    });
}

internal sealed class StandingDraftService(GatewayStore store, TelegramTransport telegram)
{
    internal async Task<JsonObject> CallAsync(BotConfig bot, ReplySource source, string tool, JsonObject args, CancellationToken ct)
    {
        if (tool == "send_message")
        {
            if (args.Count != 2 || args.Any(k => k.Key is not ("text" or "request_id")) ||
                args["request_id"] is not JsonValue key || !key.TryGetValue<string>(out var requestId) ||
                string.IsNullOrWhiteSpace(requestId) || requestId.Length > 256 || requestId.Contains('\0') ||
                args["text"] is not JsonValue value || !value.TryGetValue<string>(out var message) ||
                !TelegramText.Valid(message))
                throw new ApiError("invalid_arguments");
            var entry = store.CreateStanding(bot,source,message,requestId,direct:true);
            var result = await SendAsync(bot,source,entry.Id,true,ct);
            return new JsonObject
            {
                ["request_id"] = requestId, ["status"] = result.State, ["receipt"] =
                    result.Receipt is null ? null : JsonNode.Parse(result.Receipt)
            };
        }
        if (tool == "create_draft")
        {
            if (args.Any(k => k.Key is not ("chat_id" or "topic_id" or "text" or "task_id" or "attachments" or "reply_to_message_id")) ||
                args["attachments"] is not (null or JsonArray { Count: 0 }) || args["reply_to_message_id"] is not null ||
                TelegramIngress.Number(args["chat_id"],-TelegramIngress.MaxId,-1) != source.StandingChat ||
                TelegramIngress.Number(args["topic_id"],1,int.MaxValue) != source.StandingTopic)
                throw new ApiError("standing_scope_denied",403);
            var text = (string?)args["text"];
            var task = (string?)args["task_id"] ?? "";
            if (!TelegramText.Valid(text) ||
                task.Length>256 || task.Contains('\0'))
                throw new ApiError("invalid_draft");
            return View(store.CreateStanding(bot,source,text,task));
        }
        if (args.Count != 1 || args["draft_id"] is not JsonValue idNode || !idNode.TryGetValue<string>(out var id) ||
            !Regex.IsMatch(id,@"\A[0-9a-f]{32}\z"))
            throw new ApiError("invalid_draft_id");
        return View(await SendAsync(bot,source,id,tool == "send_draft",ct));
    }

    private async Task<StandingDraft> SendAsync(BotConfig bot, ReplySource source, string id, bool send, CancellationToken ct)
    {
        if (send && store.ClaimStanding(bot,source,id) is { } draft)
        {
            async Task<JsonObject> SendPart(string part)
            {
                for (var attempt = 1; ; attempt++)
                {
                    try { return await telegram.SendStandingAsync(bot,source,draft.Chat,draft.Topic,part,ct); }
                    catch (TelegramRejectedException ex) when (attempt < 3 && (ex.SafeToRetry || ex.Code == 429) &&
                        (ex.RetryAfter ?? attempt) <= 5)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, ex.RetryAfter ?? attempt)), ct);
                    }
                }
            }

            using var pending = store.TrackText(bot, draft.Text);
            var message = new TelegramText(draft.Text, agentHeader: source.Id == "agent_channel");
            string state;
            try
            {
                await message.SendAsync(SendPart, receipt =>
                {
                    receipt["operation_id"] = draft.Id;
                    store.SaveStandingPart(bot, draft, receipt);
                });
                state = "sent";
            }
            catch (TelegramRejectedException) { state = "failed"; }
            catch (TelegramUncertainException) { state = "unknown"; }
            catch (OperationCanceledException) { state = "unknown"; }
            if (message.Receipt is { } receipt) receipt["operation_id"] = draft.Id;
            store.FinishStanding(bot,source,draft,state,message.Receipt);
        }
        return store.FindStanding(bot,source,id) ?? throw new ApiError("draft_unavailable",404);
    }

    private static JsonObject View(StandingDraft draft) => new()
    {
        ["draft_id"]=draft.Id, ["status"]=draft.State=="pending" ? "pending-scoped-send" : draft.State,
        ["approval_mode"]="standing", ["expires_at"]=draft.Expiry,
        ["receipt"]=draft.Receipt==null ? null : JsonNode.Parse(draft.Receipt)
    };
}
