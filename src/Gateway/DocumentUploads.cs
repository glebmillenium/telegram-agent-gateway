using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

namespace TelegramGateway;

internal sealed record DocumentDestination(long Chat, long? Topic, long? Parent, string? EventId);

internal sealed record VisualFileFormat(string Method, string Field, string ContentType, int MaxBytes)
{
    internal static VisualFileFormat FromName(string kind, string filename, bool visual)
    {
        if (!visual) return new("sendDocument","document","application/octet-stream",DocumentUploads.MaxDocumentBytes);
        return (kind,Path.GetExtension(filename).ToLowerInvariant()) switch
        {
            ("sticker",".webp") => new("sendSticker","sticker","image/webp",512*1024),
            ("sticker",".tgs") => new("sendSticker","sticker","application/x-tgsticker",64*1024),
            ("sticker",".webm") => new("sendSticker","sticker","video/webm",256*1024),
            ("gif",".gif") => new("sendAnimation","animation","image/gif",DocumentUploads.MaxDocumentBytes),
            ("gif",".mp4") => new("sendAnimation","animation","video/mp4",DocumentUploads.MaxDocumentBytes),
            _ => throw new ApiError("invalid_visual_format")
        };
    }
}

public sealed partial class GatewayStore
{
    private const string DocumentView = """
        SELECT request, filename, bytes, chat, topic, parent, state, receipt, error, media_kind
        FROM document_sends WHERE bot=$p0 AND source=$p1 AND request=$p2
        """;

    internal (bool Claimed, JsonObject Status) ReserveDocument(BotConfig bot, ReplySource source, string requestId,
        string digest, DocumentDestination destination, string filename, long bytes, string caption, string kind) => Write(() =>
    {
        var changed = Execute("""
            INSERT INTO document_sends(bot,source,request,digest,chat,topic,parent,event,filename,bytes,caption,media_kind,state)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,'sending') ON CONFLICT(bot,source,request) DO NOTHING
            """,bot.Id,source.Id,requestId,digest,destination.Chat,destination.Topic,destination.Parent,destination.EventId,filename,bytes,caption,kind);
        if (!string.Equals((string?)Scalar("SELECT digest FROM document_sends WHERE bot=$p0 AND source=$p1 AND request=$p2",
                bot.Id,source.Id,requestId),digest,StringComparison.Ordinal))
            throw new ApiError("request_id_conflict",409);
        return (changed == 1, DocumentStatusCore(bot,source,requestId));
    });

    internal JsonObject FinishDocument(BotConfig bot, ReplySource source, string requestId,
        string state, JsonObject? receipt, string? error) => Write(() =>
    {
        Execute("""
            UPDATE document_sends SET state=$p3,receipt=$p4,error=$p5,sent_mid=$p6
            WHERE bot=$p0 AND source=$p1 AND request=$p2 AND state='sending'
            """,bot.Id,source.Id,requestId,state,receipt?.ToJsonString(),error,(long?)receipt?["message_id"]);
        if (state=="sent" && receipt is not null)
            Execute("INSERT OR IGNORE INTO verified_outbound VALUES($p0,$p1,$p2,$p3)",bot.Id,
                (long)receipt["chat_id"]!, (long?)receipt["topic_id"] ?? -1L,(long)receipt["message_id"]!);
        return DocumentStatusCore(bot,source,requestId);
    });

    internal JsonObject DocumentStatus(BotConfig bot, ReplySource source, string requestId)
    {
        lock (gate) return DocumentStatusCore(bot,source,requestId);
    }

    private JsonObject DocumentStatusCore(BotConfig bot, ReplySource source, string requestId)
    {
        var row = Rows(DocumentView,bot.Id,source.Id,requestId).FirstOrDefault() as JsonObject
            ?? throw new ApiError("document_request_unavailable",404);
        var status = new JsonObject
        {
            ["request_id"]=requestId, ["status"]=row["state"]?.DeepClone(),
            ["file_name"]=row["filename"]?.DeepClone(), ["bytes"]=row["bytes"]?.DeepClone(),
            ["chat_id"]=row["chat"]?.DeepClone(), ["topic_id"]=row["topic"]?.DeepClone(),
            ["reply_to_message_id"]=row["parent"]?.DeepClone(),
            ["receipt"]=row["receipt"]?.DeepClone(),
            ["error"]=row["error"]?.DeepClone()
        };
        if ((string?)row["media_kind"] != "document") status["kind"]=row["media_kind"]?.DeepClone();
        return status;
    }
}

internal sealed class DocumentUploads(GatewayStore store, ReplyService replies, TelegramTransport telegram)
{
    internal const int MaxDocumentBytes = 50 * 1024 * 1024;
    private const int MaxRequestBytes = MaxDocumentBytes + 64 * 1024;
    private static readonly Regex RequestPattern = new(@"\A[A-Za-z0-9_.:-]{1,200}\z", RegexOptions.CultureInvariant);

    internal async Task<JsonObject> SendAsync(HttpContext http, BotConfig bot, ReplySource source, CancellationToken stopping,
        bool visual = false)
    {
        if (visual && http.Request.HasJsonContentType())
            return await SendEmojiAsync(http,bot,source,stopping);
        if (http.Request.ContentType is not { } mediaType ||
            !mediaType.StartsWith("multipart/form-data;",StringComparison.OrdinalIgnoreCase))
            throw new ApiError("expected_multipart",415);
        if (http.Request.ContentLength > MaxRequestBytes)
            throw new ApiError("document_too_large",413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly:false } bodyLimit)
            bodyLimit.MaxRequestBodySize = MaxRequestBytes;
        http.Features.Set<IFormFeature>(new FormFeature(http.Request, new FormOptions
        {
            ValueCountLimit = 8, MultipartBodyLengthLimit = MaxRequestBytes
        }));
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (form.Files.Count != 1 || form.Files[0].Name != "document" ||
            form.Any(field => !AllowedField(field.Key,visual) || field.Value.Count != 1))
            throw new ApiError("invalid_arguments");

        var file = form.Files[0];
        var filename = file.FileName;
        if (file.Length <= 0 || !SafeFileName(filename))
            throw new ApiError("invalid_document");
        var kind = visual ? form["kind"].ToString() : "document";
        var format = VisualFileFormat.FromName(kind,filename,visual);
        if (file.Length > format.MaxBytes) throw new ApiError("document_too_large",413);
        var requestId = CheckRequestId(form["request_id"].ToString());
        var caption = form["caption"].ToString();
        if (kind=="sticker" && form.ContainsKey("caption") ||
            caption.Contains('\0') || caption.EnumerateRunes().Count() > 1024)
            throw new ApiError("invalid_document_caption");
        var destination = visual
            ? ReplyDestination(bot,source,form["event_id"].ToString()).Destination
            : Destination(bot,source,form);

        await using var read = file.OpenReadStream();
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(read,http.RequestAborted));
        // Preserve the digest of already-sent documents across upgrades.
        var metadata = kind=="document" ? JsonSerializer.Serialize(new { destination, filename, file.Length, caption, digest }) :
            JsonSerializer.Serialize(new { kind, destination, filename, file.Length, caption, digest });
        return await DeliverAsync(bot,source,requestId,Hash.Of(metadata),destination,filename,file.Length,caption,kind,async () =>
        {
            await using var content = file.OpenReadStream();
            return await telegram.SendVisualFileAsync(bot,destination,filename,caption,content,format,stopping);
        });
    }

    private static bool AllowedField(string key, bool visual) => visual
        ? key is "request_id" or "event_id" or "kind" or "caption"
        : key is "request_id" or "event_id" or "chat_id" or "topic_id" or "caption";

    private async Task<JsonObject> SendEmojiAsync(HttpContext http, BotConfig bot, ReplySource source, CancellationToken stopping)
    {
        if (await JsonNode.ParseAsync(http.Request.Body,cancellationToken:http.RequestAborted) is not JsonObject args ||
            args.Count != 4 || Required(args,"kind") != "emoji")
            throw new ApiError("invalid_arguments");
        var requestId = CheckRequestId(Required(args,"request_id"));
        var emoji = Required(args,"emoji");
        if (string.IsNullOrWhiteSpace(emoji) || emoji.EnumerateRunes().Count() > 32 ||
            emoji.EnumerateRunes().Any(rune => Rune.IsControl(rune) || Rune.IsLetter(rune) || rune.Value=='@'))
            throw new ApiError("invalid_emoji");
        var (ev,destination) = ReplyDestination(bot,source,Required(args,"event_id"));
        var digest = Hash.Of(JsonSerializer.Serialize(new { kind="emoji", destination, emoji }));
        return await DeliverAsync(bot,source,requestId,digest,destination,"",Encoding.UTF8.GetByteCount(emoji),emoji,"emoji",
            () => telegram.SendReplyAsync(bot,ev.Envelope,emoji,stopping,strictParentReceipt:true));
    }

    private async Task<JsonObject> DeliverAsync(BotConfig bot, ReplySource source, string requestId, string digest,
        DocumentDestination destination, string filename, long bytes, string caption, string kind, Func<Task<JsonObject>> send)
    {
        var reserved = store.ReserveDocument(bot,source,requestId,digest,destination,filename,bytes,caption,kind);
        if (!reserved.Claimed) return reserved.Status;
        JsonObject? receipt = null;
        string state = "unknown";
        string? error = "telegram_unconfirmed";
        try
        {
            receipt = await send();
            state = "sent";
            error = null;
        }
        catch (TelegramRejectedException ex)
        {
            state = "failed";
            error = ex.Reason ?? (ex.Code is null ? "telegram_preflight_failed" : $"telegram_{ex.Code}");
        }
        catch (Exception)
        {
            // Even an unexpected post-claim error may follow a successful POST.
            // Persist unknown rather than leave a stuck sending state or leak transport details.
        }
        return store.FinishDocument(bot,source,requestId,state,receipt,error);
    }

    internal async Task<JsonObject> StatusAsync(HttpContext http, BotConfig bot, ReplySource source)
    {
        if (!http.Request.HasJsonContentType()) throw new ApiError("expected_json",415);
        if (await JsonNode.ParseAsync(http.Request.Body,cancellationToken:http.RequestAborted) is not JsonObject args ||
            args.Count != 1 || args["request_id"] is not JsonValue idNode || !idNode.TryGetValue<string>(out var id))
            throw new ApiError("invalid_arguments");
        return store.DocumentStatus(bot,source,CheckRequestId(id));
    }

    private DocumentDestination Destination(BotConfig bot, ReplySource source, IFormCollection form)
    {
        if (form.TryGetValue("event_id",out var eventValue))
        {
            if (form.ContainsKey("chat_id") || form.ContainsKey("topic_id"))
                throw new ApiError("document_scope_denied",403);
            return ReplyDestination(bot,source,eventValue.ToString()).Destination;
        }
        if (!long.TryParse(form["chat_id"].ToString(),out var chat) || chat is >=0 or < -TelegramIngress.MaxId)
            throw new ApiError("invalid_arguments");
        long? topic = null;
        if (form.ContainsKey("topic_id"))
        {
            if (!long.TryParse(form["topic_id"].ToString(),out var id) || id is <1 or >int.MaxValue)
                throw new ApiError("invalid_arguments");
            topic = id;
        }
        if (!TelegramIngress.AllowsScope(bot,chat,topic) ||
            !source.DirectReply && (source.StandingChat != chat || source.StandingTopic != topic))
            throw new ApiError("document_scope_denied",403);
        return new(chat,topic,null,null);
    }

    private (StoredEvent Event, DocumentDestination Destination) ReplyDestination(BotConfig bot, ReplySource source, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ApiError("invalid_arguments");
        if (source.StandingChat is not null && source.WebhookRoute is null && !source.DirectReply && source.VerifiedSlackRoute is null)
            throw new ApiError("document_scope_denied",403);
        var ev = replies.Authorize(bot,id,source);
        if (!source.DirectReply && source.VerifiedSlackRoute is { } slack && !store.IsRoutedEvent(id,slack))
            throw new ApiError("event_unavailable",404);
        var data = (JsonObject)ev.Envelope["data"]!;
        return (ev,new(TelegramIngress.Number(data["chat_id"],-TelegramIngress.MaxId,-1),
            data["topic_id"] is { } topicNode ? TelegramIngress.Number(topicNode,1,int.MaxValue) : null,
            TelegramIngress.Number(data["message_id"],1,int.MaxValue),id));
    }

    private static string Required(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw new ApiError("invalid_arguments");

    internal static bool SafeFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && name is not ("." or "..") &&
        !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':');

    private static string CheckRequestId(string id) =>
        RequestPattern.IsMatch(id) ? id : throw new ApiError("invalid_arguments");
}
