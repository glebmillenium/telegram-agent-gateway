using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace TelegramGateway.Tests;

public sealed class DocumentUploadTests
{
    private const long Chat = -12345;
    private const int Topic = 17;
    private const string EventId = "bot:document_bot:tg--12345-17-81";

    [Fact]
    public async Task SendsBytesInOriginalTopicAndReplaysConfirmedReceipt()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        var bytes = Enumerable.Range(0,70000).Select(i => (byte)(i%251)).ToArray();
        using var rejected = await fixture.Post(bytes,"bad-scope",chat:-99999);
        Assert.Equal(HttpStatusCode.Forbidden,rejected.StatusCode);
        Assert.Empty(fixture.Transport.Uploads);

        using var sent = await fixture.Post(bytes,"document-1",eventId:EventId);
        Assert.True(sent.StatusCode==HttpStatusCode.OK,await sent.Content.ReadAsStringAsync());
        var first = (await sent.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("sent",(string?)first["status"]);
        Assert.Equal(2001L,(long)first["receipt"]!["message_id"]!);
        var observed = Assert.Single(fixture.Transport.Uploads);
        Assert.Equal("test-отчёт.bin",observed.Filename);
        Assert.Equal(Chat,observed.ChatId);
        Assert.Equal(Topic,observed.TopicId);
        Assert.Equal(81L,observed.ParentId);
        Assert.Equal("fixture caption",observed.Caption);
        Assert.Equal(bytes,observed.Bytes);

        using var repeated = await fixture.Post(bytes,"document-1",eventId:EventId);
        Assert.True(JsonNode.DeepEquals(first,await repeated.Content.ReadFromJsonAsync<JsonObject>()));
        using var different = await fixture.Post([0,1,2],"document-1",eventId:EventId);
        Assert.Equal(HttpStatusCode.Conflict,different.StatusCode);
        using var status = await fixture.Status("document-1");
        Assert.True(JsonNode.DeepEquals(first,await status.Content.ReadFromJsonAsync<JsonObject>()));
        Assert.Single(fixture.Transport.Uploads);
    }

    [Fact]
    public async Task UnknownFileSendIsNotRepeatedAndDoesNotBlockLaterUpload()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        fixture.Transport.LoseReceipt = true;
        using var lost = await fixture.Post([1,2,3],"lost",chat:Chat,topic:Topic);
        Assert.Equal("unknown",(string?)(await lost.Content.ReadFromJsonAsync<JsonObject>())?["status"]);
        using var repeated = await fixture.Post([1,2,3],"lost",chat:Chat,topic:Topic);
        Assert.Equal("unknown",(string?)(await repeated.Content.ReadFromJsonAsync<JsonObject>())?["status"]);
        fixture.Transport.LoseReceipt = false;
        using var next = await fixture.Post([1,2,3],"new",chat:Chat,topic:Topic);
        Assert.True((string?)(await next.Content.ReadFromJsonAsync<JsonObject>())?["status"]=="sent",await next.Content.ReadAsStringAsync());
        Assert.Equal(2,fixture.Transport.Uploads.Count);
    }

    [Theory]
    [InlineData("sticker","sample.webp","sendSticker")]
    [InlineData("sticker","sample.tgs","sendSticker")]
    [InlineData("sticker","sample.webm","sendSticker")]
    [InlineData("gif","sample.gif","sendAnimation")]
    [InlineData("gif","sample.mp4","sendAnimation")]
    public async Task VisualFilesUseNativeMethodAndDoNotResend(string kind,string filename,string method)
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        var caption = kind=="gif" ? "animation caption" : null;
        using var first = await fixture.Post([1,2,3],"visual",eventId:EventId,kind:kind,filename:filename,caption:caption);
        Assert.True(first.IsSuccessStatusCode,await first.Content.ReadAsStringAsync());
        var answer = (await first.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("sent",(string?)answer["status"]);
        Assert.Equal(kind,(string?)answer["kind"]);
        var outbound = Assert.Single(fixture.Transport.Uploads);
        Assert.Equal(method,outbound.Method);
        Assert.Equal(filename,outbound.Filename);
        Assert.Equal(caption,outbound.Caption);
        Assert.Equal(Topic,outbound.TopicId);
        Assert.Equal(81L,outbound.ParentId);
        using var replay = await fixture.Post([1,2,3],"visual",eventId:EventId,kind:kind,filename:filename,caption:caption);
        Assert.True(JsonNode.DeepEquals(answer,await replay.Content.ReadFromJsonAsync<JsonObject>()));
        Assert.Single(fixture.Transport.Uploads);
        Assert.Empty(fixture.Transport.Messages);
    }

    [Fact]
    public async Task EmojiIsATextReplyAndOnlyUsesAnAuthorizedOriginal()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        using var missing = await fixture.PostEmoji("not-authorized","👍",eventId:EventId+"0");
        Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
        Assert.Empty(fixture.Transport.Messages);
        using var first = await fixture.PostEmoji("emoji-1","👍");
        var answer = (await first.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("sent",(string?)answer["status"]);
        Assert.Equal("emoji",(string?)answer["kind"]);
        var payload = Assert.Single(fixture.Transport.Messages);
        Assert.Equal("👍",(string?)payload["text"]);
        Assert.Equal(Topic,(int)payload["message_thread_id"]!);
        Assert.Equal(81L,(long)payload["reply_parameters"]!["message_id"]!);
        Assert.False((bool)payload["reply_parameters"]!["allow_sending_without_reply"]!);
        using var replay = await fixture.PostEmoji("emoji-1","👍");
        Assert.True(JsonNode.DeepEquals(answer,await replay.Content.ReadFromJsonAsync<JsonObject>()));
        Assert.Single(fixture.Transport.Messages);
        Assert.Empty(fixture.Transport.Uploads);
    }

    [Fact]
    public async Task DeletedOriginalFailsAndIsReplayedAsFailure()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        fixture.Transport.RejectReplyParent = true;
        using var first = await fixture.Post([1,2,3],"rejected",eventId:EventId,kind:"sticker",filename:"x.webp");
        var failed = (await first.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("failed",(string?)failed["status"]);
        Assert.Equal("telegram_reply_parent_missing",(string?)failed["error"]);
        Assert.Null(failed["receipt"]);
        using var replay = await fixture.Post([1,2,3],"rejected",eventId:EventId,kind:"sticker",filename:"x.webp");
        Assert.True(JsonNode.DeepEquals(failed,await replay.Content.ReadFromJsonAsync<JsonObject>()));
        Assert.Single(fixture.Transport.Uploads);
        fixture.Transport.RejectReplyParent = false;
        using var next = await fixture.Post([1,2,3],"next",eventId:EventId,kind:"gif",filename:"x.gif");
        Assert.Equal("sent",(string?)(await next.Content.ReadFromJsonAsync<JsonObject>())?["status"]);
    }

    private sealed record Upload(string Method, string Filename, byte[] Bytes, long ChatId, int? TopicId, long? ParentId, string? Caption);

    private sealed class TelegramFixture : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<Upload> Uploads = new();
        internal readonly ConcurrentQueue<JsonObject> Messages = new();
        internal bool LoseReceipt { get; set; }
        internal bool RejectReplyParent { get; set; }
        private int lastId = 2000;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("https://api.telegram.org",uri.GetLeftPart(UriPartial.Authority));
            var method = uri.Segments.Last();
            if (method is "sendDocument" or "sendSticker" or "sendAnimation")
            {
                var field = method switch { "sendSticker" => "sticker", "sendAnimation" => "animation", _ => "document" };
                var fields = Assert.IsType<MultipartFormDataContent>(request.Content)
                    .ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                async Task<string?> Field(string key) =>
                    fields.TryGetValue(key,out var value) ? await value.ReadAsStringAsync(ct) : null;
                long chat = long.Parse((await Field("chat_id"))!,System.Globalization.CultureInfo.InvariantCulture);
                int? topic = await Field("message_thread_id") is { } topicText
                    ? int.Parse(topicText,System.Globalization.CultureInfo.InvariantCulture) : null;
                var parent = await Field("reply_parameters") is { } replyJson ? JsonNode.Parse(replyJson) : null;
                long? parentId = (long?)parent?["message_id"];
                if (parent is not null) Assert.False((bool)parent["allow_sending_without_reply"]!);
                var document = fields[field];
                Uploads.Enqueue(new(method,document.Headers.ContentDisposition!.FileNameStar!,await document.ReadAsByteArrayAsync(ct),
                    chat,topic,parentId,await Field("caption")));
                if (LoseReceipt) throw new HttpRequestException("fixture lost document response");
                if (RejectReplyParent)
                    return new(HttpStatusCode.BadRequest) { Content=JsonContent.Create(new
                        { ok=false,error_code=400,description="Bad Request: message to be replied not found" }) };
                return Respond(new JsonObject
                {
                    ["chat"]=new JsonObject { ["id"]=chat }, ["message_thread_id"]=topic,
                    ["message_id"]=Interlocked.Increment(ref lastId),
                    ["reply_to_message"]=parentId is { } p ? new JsonObject { ["message_id"]=p } : null,
                    [field]=new JsonObject { ["file_id"]="fixture_document" }
                });
            }
            var input = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
            if (method == "sendMessage") Messages.Enqueue(input!);
            object result = method switch
            {
                "getMe" => new { id=551,is_bot=true,username="document_bot" },
                "getWebhookInfo" => new { url="" },
                "getChat" => new { id=Chat,type="supergroup" },
                "getChatMember" => new { user=new { id=551 },status="member" },
                "getUpdates" when (long)input!["offset"]! < 21 => new[] { new { update_id=20,message=new
                {
                    message_id=81,date=1700000000,chat=new { id=Chat,type="supergroup" },
                    from=new { id=41,is_bot=false },message_thread_id=Topic,text="@document_bot fixture"
                } } },
                "getUpdates" => Array.Empty<object>(),
                "sendMessage" => new { chat=new { id=Chat }, message_thread_id=(long?)input!["message_thread_id"],
                    message_id=Interlocked.Increment(ref lastId),reply_to_message=new { message_id=(long)input["reply_parameters"]!["message_id"]! } },
                _ => throw new InvalidOperationException("Unexpected Telegram call")
            };
            return Respond(result);
        }

        private static HttpResponseMessage Respond(object value) =>
            new(HttpStatusCode.OK) { Content=JsonContent.Create(new { ok=true,result=value }) };
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo state = Directory.CreateTempSubdirectory("gateway-documents-");
        private readonly string prefix = "GATEWAY_DOCS_" + Guid.NewGuid().ToString("N");
        private readonly string credential = "document-test-" + Guid.NewGuid().ToString("N");
        internal readonly TelegramFixture Transport = new();
        private readonly HttpClient client = new(new HttpClientHandler { UseProxy=false });
        private WebApplication? app;

        public async Task StartAsync()
        {
            using var probe = new TcpListener(IPAddress.Loopback,0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Environment.SetEnvironmentVariable(prefix+"_BOT","551:TEST");
            Environment.SetEnvironmentVariable(prefix+"_REPLY",credential);
            var bot = new BotConfig
            {
                Id="fixture",TokenEnv=prefix+"_BOT",ReplyTokenEnv=prefix+"_REPLY",
                Options=new JsonObject { ["username"]="document_bot",["expected_bot_id"]=551L,
                    ["scopes"]=new JsonArray(new JsonObject { ["chat_id"]=Chat }) }
            };
            var cfg = new GatewayConfig { Port=port,StateDirectory=state.FullName,Bots=[bot] };
            app = GatewayApp.Build(cfg,services => services.AddSingleton(_ => new HttpClient(Transport,disposeHandler:false)));
            client.BaseAddress = new Uri(cfg.ApiBase);
            await app.StartAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var store = app.Services.GetRequiredService<GatewayStore>();
            while (store.Event(EventId) is null) await Task.Delay(20,timeout.Token);
        }

        public async Task<HttpResponseMessage> Post(byte[] contents,string id,string? eventId = null,long? chat = null,int? topic = null,
            string? kind = null,string filename = "test-отчёт.bin",string? caption = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,kind is null ? "/local/document" : "/local/visual-reply");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",credential);
            using var body = new MultipartFormDataContent();
            body.Add(new StringContent(id),"request_id");
            if (eventId is not null) body.Add(new StringContent(eventId),"event_id");
            if (chat.HasValue) body.Add(new StringContent(chat.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),"chat_id");
            if (topic.HasValue) body.Add(new StringContent(topic.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),"topic_id");
            if (kind is not null) body.Add(new StringContent(kind),"kind");
            if (kind is null || caption is not null) body.Add(new StringContent(caption ?? "fixture caption"),"caption");
            body.Add(new ByteArrayContent(contents),"document",filename);
            request.Content = body;
            return await client.SendAsync(request);
        }

        public async Task<HttpResponseMessage> PostEmoji(string id,string emoji,string eventId = EventId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,"/local/visual-reply");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",credential);
            request.Content = JsonContent.Create(new { kind="emoji",request_id=id,event_id=eventId,emoji });
            return await client.SendAsync(request);
        }

        public async Task<HttpResponseMessage> Status(string id)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,"/local/document-status");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",credential);
            request.Content = JsonContent.Create(new { request_id=id });
            return await client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            client.Dispose();
            Transport.Dispose();
            Environment.SetEnvironmentVariable(prefix+"_BOT",null);
            Environment.SetEnvironmentVariable(prefix+"_REPLY",null);
            state.Delete(true);
        }
    }
}
