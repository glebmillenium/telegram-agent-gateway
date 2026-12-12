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

    private sealed record Upload(string Filename, byte[] Bytes, long ChatId, int? TopicId, long? ParentId, string? Caption);

    private sealed class TelegramFixture : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<Upload> Uploads = new();
        internal bool LoseReceipt { get; set; }
        private int lastId = 2000;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("https://api.telegram.org",uri.GetLeftPart(UriPartial.Authority));
            if (uri.Segments.Last() == "sendDocument")
            {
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
                var document = fields["document"];
                Uploads.Enqueue(new(document.Headers.ContentDisposition!.FileNameStar!,await document.ReadAsByteArrayAsync(ct),
                    chat,topic,parentId,await Field("caption")));
                if (LoseReceipt) throw new HttpRequestException("fixture lost document response");
                var receipt = new { chat=new { id=chat }, message_thread_id=topic, message_id=Interlocked.Increment(ref lastId),
                    reply_to_message=parentId.HasValue ? new { message_id=parentId.Value } : null,
                    document=new { file_id="fixture_document" } };
                return Respond(receipt);
            }
            var input = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
            object result = uri.Segments.Last() switch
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

        public async Task<HttpResponseMessage> Post(byte[] contents,string id,string? eventId = null,long? chat = null,int? topic = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,"/local/document");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",credential);
            using var body = new MultipartFormDataContent();
            body.Add(new StringContent(id),"request_id");
            if (eventId is not null) body.Add(new StringContent(eventId),"event_id");
            if (chat.HasValue) body.Add(new StringContent(chat.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),"chat_id");
            if (topic.HasValue) body.Add(new StringContent(topic.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),"topic_id");
            body.Add(new StringContent("fixture caption"),"caption");
            body.Add(new ByteArrayContent(contents),"document","test-отчёт.bin");
            request.Content = body;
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
