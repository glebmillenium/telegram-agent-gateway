using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace TelegramGateway;

public sealed partial class TelegramTransport
{
    internal async Task<JsonObject> SendVisualFileAsync(BotConfig bot, DocumentDestination destination, string filename,
        string caption, Stream content, VisualFileFormat format, CancellationToken ct)
    {
        if (!TelegramIngress.AllowsScope(bot,destination.Chat,destination.Topic) ||
            !DocumentUploads.SafeFileName(filename))
            throw new TelegramRejectedException("Telegram document destination is not authorized.");
        var endpoint = await VerifiedEndpointAsync(bot,ct);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(destination.Chat.ToString(CultureInfo.InvariantCulture)),"chat_id");
        if (destination.Topic is { } topic)
            form.Add(new StringContent(topic.ToString(CultureInfo.InvariantCulture)),"message_thread_id");
        if (destination.Parent is { } parent)
            form.Add(new StringContent(new JsonObject
            {
                ["message_id"]=parent,["allow_sending_without_reply"]=false
            }.ToJsonString()),"reply_parameters");
        if (caption.Length > 0) form.Add(new StringContent(caption),"caption");
        using var part = new StreamContent(content);
        part.Headers.ContentType = new MediaTypeHeaderValue(format.ContentType);
        form.Add(part,format.Field,filename);

        var result = await RequestAsync(endpoint,format.Method,form,180,ct,mutatesTelegram:true,hasReply:destination.Parent is not null);
        try
        {
            var mid = TelegramIngress.Number(result["message_id"],1,int.MaxValue);
            var actualChat = TelegramIngress.Number(result["chat"]?["id"],-TelegramIngress.MaxId,-1);
            long? actualTopic = result["message_thread_id"] is { } found ? TelegramIngress.Number(found,1,int.MaxValue) : null;
            bool topicMatches = actualTopic == destination.Topic || (destination.Topic is null && actualTopic == 1);
            if (actualChat != destination.Chat || !topicMatches || result[format.Field] is not JsonObject document ||
                document["file_id"] is not JsonValue idNode || !idNode.TryGetValue<string>(out var fileId) ||
                !TelegramAttachments.IsFileId(fileId) ||
                destination.Parent is { } replyParent &&
                    TelegramIngress.Number(result["reply_to_message"]?["message_id"],1,int.MaxValue) != replyParent)
                throw new TelegramUncertainException();
            return new JsonObject
            {
                ["chat_id"]=destination.Chat,["topic_id"]=destination.Topic,["message_id"]=mid,
                ["reply_to_message_id"]=destination.Parent
            };
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or FormatException)
        { throw new TelegramUncertainException(); }
    }
}
