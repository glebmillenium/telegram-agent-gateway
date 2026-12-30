using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace TelegramGateway.Tests;

public sealed class ReplyApiTests
{
    private const string Id = "bot:fixture_bot:tg--12345-17-81";
    private const string Credential = "only-a-test-reply-bearer";
    private const string OtherCredential = "only-another-test-bearer";
    private static readonly CancellationToken TestTimeout = CancellationToken.None;

    private sealed class TelegramFixture : HttpMessageHandler
    {
        public readonly ConcurrentQueue<JsonObject> Sends = new();
        public readonly ConcurrentQueue<long> Marks = new();
        public JsonArray? Batch { get; set; }
        public bool LoseReceipt { get; set; }
        public int? FailSecondPost { get; set; }
        public string? Media { get; set; }
        public string FilePath { get; set; } = "files/fixture.bin";
        public static readonly byte[] FileBytes = [65, 0, 255, 66];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://api.telegram.org", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/file/bot555:TEST/files/fixture.bin", request.RequestUri.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(FileBytes) };
            }
            var data = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
            object result;
            switch (request.RequestUri.Segments.Last())
            {
                case "getMe": result = request.RequestUri.AbsolutePath.Contains("556:TEST", StringComparison.Ordinal) ? new { id=556, is_bot=true, username="target_bot" } : new { id=555, is_bot=true, username="fixture_bot" }; break;
                case "getWebhookInfo": result = new { url="" }; break;
                case "getChat": result = new { id=-12345, type="supergroup" }; break;
                case "getChatMember": result = new { user=new { id=(long)data!["user_id"]! }, status="member" }; break;
                case "getFile":
                    Assert.Equal("file-fixture", (string?)data!["file_id"]);
                    result = new { file_path = FilePath, file_size = FileBytes.Length };
                    break;
                case "setMessageReaction":
                    Marks.Enqueue((long)data!["message_id"]!);
                    result = true;
                    break;
                case "getUpdates" when Batch is not null:
                    Assert.Contains("message_reaction_count", data!["allowed_updates"]!.ToString());
                    result = (long)data!["offset"]! < 21 ? Batch : new JsonArray();
                    break;
                case "getUpdates" when Media is not null:
                    var message = JsonNode.Parse("""{"message_id":81,"date":1700000000,"chat":{"id":-12345,"type":"supergroup"},"from":{"id":41,"is_bot":false},"message_thread_id":17,"caption":"@fixture_bot media"}""")!.AsObject();
                    var file = new JsonObject { ["file_id"]="file-fixture", ["file_name"]="fixture.bin" };
                    message[Media] = Media == "photo" ? new JsonArray(file) : file;
                    result = (long)data!["offset"]! < 21 ? new JsonArray(new JsonObject { ["update_id"]=20, ["message"]=message }) : new JsonArray();
                    break;
                case "getUpdates":
                    result = (long)data!["offset"]! < 21 ? new[] { new { update_id=20, message=new
                    {
                        message_id=81, date=1700000000, chat=new { id=-12345, type="supergroup" },
                        from=new { id=41, is_bot=false }, message_thread_id=17, text="@fixture_bot test 🌍"
                    } } } : Array.Empty<object>();
                    break;
                case "sendMessage":
                    Assert.False(data!.ContainsKey("protect_content"));
                    Assert.False(data.ContainsKey("link_preview_options"));
                    Sends.Enqueue(data);
                    await Task.Delay(30, ct);
                    if (Sends.Count == 2 && FailSecondPost is int code)
                        return new((HttpStatusCode)code) { Content=JsonContent.Create(new
                            { ok=false, error_code=code, parameters=new { retry_after=1 } }) };
                    if (LoseReceipt) throw new HttpRequestException("fixture lost response");
                    result = new { chat=new { id=-12345 }, message_thread_id=(long?)data!["message_thread_id"], message_id=1000+Sends.Count,
                        reply_to_message=data["reply_parameters"] is { } parent ? new { message_id=(long)parent["message_id"]! } : null };
                    break;
                default: throw new InvalidOperationException("Unexpected outgoing method");
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok=true, result }) };
        }
    }

    private sealed class Instance : IAsyncDisposable
    {
        private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("tg-net-api-test-");
        private readonly string stem = "TGNET_TEST_" + Guid.NewGuid().ToString("N");
        public readonly TelegramFixture Telegram = new();
        public GatewayConfig Config { get; }
        public WebApplication? App;
        public readonly ConcurrentQueue<JsonObject> Delivered = new();
        private sealed class AcceptWebhook(ConcurrentQueue<JsonObject> delivered) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                delivered.Enqueue((await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        }
        public HttpClient Client { get; } = new(new HttpClientHandler { UseProxy=false, AllowAutoRedirect=false });
        public Instance(bool standing = false, bool webhook = false, bool directReply = false, bool agent = false)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            Environment.SetEnvironmentVariable(stem + "_BOT", "555:TEST");
            Environment.SetEnvironmentVariable(stem + "_REPLY", Credential);
            Environment.SetEnvironmentVariable(stem + "_OTHER", OtherCredential);
            Config = new GatewayConfig { Port=port, StateDirectory=temp.FullName, Bots=[
                new BotConfig { Id="fixture", TokenEnv=stem + "_BOT", ReplyTokenEnv=directReply ? stem + "_REPLY" : null, StandingDestination=directReply && standing ? new(-12345,17) : null, ReplySources=directReply ? [] : [
                    standing ? new("first", stem + "_REPLY", StandingChat:-12345, StandingTopic:17)
                    : new("first", stem + "_REPLY", WebhookRoute:webhook ? "grok" : null), new("second", stem + "_OTHER")],
                    Routes=webhook ? [new RouteConfig { Id="grok", Type="webhook", Options=new()
                    {
                        ["url"]="https://example.com/fixture", ["bearer_env"]=stem+"_OTHER", ["accept_status"]="200"
                    } }] : [], Options=JsonNode.Parse("""
                    {"username":"fixture_bot","scopes":[{"chat_id":-12345,"topic_id":17}]}
                    """)!.AsObject() }
            ] };
            if (agent)
            {
                Config.Bots[0].Options["expected_bot_id"] = 555L;
                Config.Bots[0].Options["scopes"] = JsonNode.Parse("""[{"chat_id":-12345}]""");
                Environment.SetEnvironmentVariable(stem + "_BOT2", "556:TEST");
                Config.Bots.Add(new BotConfig { Id="target", TokenEnv=stem + "_BOT2", ReplyTokenEnv=stem + "_OTHER", Options=JsonNode.Parse("""
                    {"username":"target_bot","expected_bot_id":556,"scopes":[{"chat_id":-12345}]}
                    """)!.AsObject() });
            }
            Client.BaseAddress = new Uri(Config.ApiBase);
            Client.Timeout = TimeSpan.FromSeconds(10);
        }
        public async Task StartAsync()
        {
            App = GatewayApp.Build(Config, services =>
            {
                services.AddSingleton(_ => new HttpClient(Telegram, disposeHandler:false));
                if (Config.Bots[0].Routes.Count != 0)
                    services.AddKeyedSingleton<HttpClient>("webhook", (_, _) => new HttpClient(new AcceptWebhook(Delivered)));
            });
            await App.StartAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var store = App.Services.GetRequiredService<GatewayStore>();
            while (store.GetOffset("fixture") != 21) await Task.Delay(20, timeout.Token);
        }
        public async Task StopAsync()
        {
            if (App == null) return;
            await App.StopAsync();
            await App.DisposeAsync();
            App = null;
        }
        public async Task<JsonObject> PostAsync(string path, object arguments, string token = Credential)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = JsonContent.Create(arguments);
            using var response = await Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            Client.Dispose();
            Telegram.Dispose();
            foreach (var suffix in new[] { "_BOT","_BOT2","_REPLY","_OTHER" }) Environment.SetEnvironmentVariable(stem + suffix, null);
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData("photo")]
    [InlineData("document")]
    [InlineData("voice")]
    public async Task DownloadsMediaFromRoutedEventAndKeepsReplyInSourceTopic(string kind)
    {
        await using var instance = new Instance(directReply:true);
        instance.Telegram.Media = kind;
        await instance.StartAsync();
        var routed = await instance.PostAsync("/mcp", Rpc("get_routed_event", new { event_id=Id }));
        var data = routed["result"]!["structuredContent"]!["data"]!;
        Assert.Equal("@fixture_bot media", (string?)data["text"]);
        var attachment = Assert.Single(data["attachments"]!.AsArray());
        Assert.Equal(kind, (string?)attachment!["kind"]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/local/attachment");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Credential);
        request.Content = JsonContent.Create(new { event_id=Id, index=0 });
        using var response = await instance.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TelegramFixture.FileBytes, await response.Content.ReadAsByteArrayAsync());
        var reply = await instance.PostAsync("/mcp", Rpc("reply_to_routed_event", new { event_id=Id, text="ok" }));
        Assert.Equal(17, (long)Assert.Single(instance.Telegram.Sends)["message_thread_id"]!);
    }

    [Theory]
    [InlineData("../out.bin")]
    [InlineData("https://elsewhere.test/secret")]
    public async Task RejectsUnsafeUpstreamFilePathWithoutExposingCredentials(string path)
    {
        await using var instance = new Instance(directReply:true);
        instance.Telegram.Media = "document";
        instance.Telegram.FilePath = path;
        await instance.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/local/attachment");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Credential);
        request.Content = JsonContent.Create(new { event_id=Id, index=0 });
        using var response = await instance.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("attachment_download_failed", (string?)(await response.Content.ReadFromJsonAsync<JsonObject>())?["error"]);
    }

    [Fact]
    public async Task HealthIdentifiesDotNetForTheWindowsTray()
    {
        await using var instance = new Instance();
        await instance.StartAsync();
        var health = await instance.Client.GetFromJsonAsync<JsonObject>("/health");
        Assert.Equal("dotnet", (string?)health?["runtime"]);
        Assert.Equal("ok", (string?)health?["status"]);
    }

    [Fact]
    public async Task BotReplyWorksWithoutSlackReceiptAndKeepsOriginalDestination()
    {
        await using var instance = new Instance(directReply:true);
        await instance.StartAsync();
        var wrong = await instance.PostAsync("/mcp", Rpc("reply_to_routed_event", new { event_id=Id+"0", text="bad" }));
        Assert.True((bool)wrong["result"]!["isError"]!);
        var read = await instance.PostAsync("/mcp", Rpc("get_routed_event", new { event_id=Id }));
        Assert.Equal(Id,(string?)read["result"]!["structuredContent"]!["eventId"]);
        var reply = Rpc("reply_to_routed_event",new { event_id=Id, reply_id="final", text="done" });
        var a = (await instance.PostAsync("/mcp",reply))["result"]!["structuredContent"]!;
        var b = (await instance.PostAsync("/mcp",reply))["result"]!["structuredContent"]!;
        Assert.Equal("sent",(string?)a["status"]);
        Assert.True(JsonNode.DeepEquals(a["receipt"], b["receipt"]));
        var send = Assert.Single(instance.Telegram.Sends);
        Assert.Equal(-12345, (long)send["chat_id"]!);
        Assert.Equal(17, (long)send["message_thread_id"]!);
        Assert.Equal(81, (long)send["reply_parameters"]!["message_id"]!);
    }

    [Fact]
    public async Task OneBotCredentialCanReplyAndKeepItsSeparateStandingDestination()
    {
        await using var instance = new Instance(standing:true, directReply:true);
        await instance.StartAsync();
        var standing = Rpc("send_message", new { request_id="lesson-unified", text="new lesson" });
        var a = (await instance.PostAsync("/mcp",standing))["result"]!["structuredContent"]!;
        Assert.Equal("sent", (string?)a["status"]);
        Assert.Null(Assert.Single(instance.Telegram.Sends)["reply_parameters"]);
        await instance.StopAsync();
        await instance.StartAsync();
        var again = (await instance.PostAsync("/mcp",standing))["result"]!["structuredContent"]!;
        Assert.True(JsonNode.DeepEquals(a,again));
        var b = (await instance.PostAsync("/mcp", Rpc("reply_to_routed_event",new { event_id=Id, text="done" })))["result"]!["structuredContent"]!;
        Assert.Equal("sent", (string?)b["status"]);
        Assert.Equal(2,instance.Telegram.Sends.Count);
    }

    [Fact]
    public async Task AgentUsesSharedGroupAndContextWithoutFixedTopic()
    {
        await using var instance = new Instance(directReply:true, agent:true);
        await instance.StartAsync();
        var forbidden = Rpc("send_agent_message",new { target="target", request_id="x", text="test", chat_id=-9999 });
        var denied=(await instance.PostAsync("/mcp",forbidden))["result"]!;
        Assert.True((bool)denied["isError"]!);
        Assert.Empty(instance.Telegram.Sends);
        var standalone=Rpc("send_agent_message",new { target="target", request_id="standalone", text="test" });
        var a=(await instance.PostAsync("/mcp",standalone))["result"]!["structuredContent"]!;
        Assert.Equal("sent",(string?)a["status"]);
        Assert.Null(Assert.Single(instance.Telegram.Sends)["message_thread_id"]);
        var b=(await instance.PostAsync("/mcp",standalone))["result"]!["structuredContent"]!;
        Assert.Equal((long)a["receipt"]!["message_id"]!,(long)b["receipt"]!["message_id"]!);
        Assert.Single(instance.Telegram.Sends);
        var contextual=Rpc("send_agent_message",new { target="target", request_id="contextual", text="test", event_id=Id });
        var c=(await instance.PostAsync("/mcp",contextual))["result"]!["structuredContent"]!;
        Assert.Equal("sent",(string?)c["status"]);
        Assert.Equal(17,(long)instance.Telegram.Sends.Last()["message_thread_id"]!);
    }

    [Fact]
    public async Task DirectAgentConversationCanContinueOnEachVerifiedReply()
    {
        await using var instance = new Instance(directReply:true, agent:true);
        await instance.StartAsync();
        var request = Rpc("send_agent_message", new { target="target", request_id="notice", text="test", topic_id=17 });
        var requested = (await instance.PostAsync("/mcp", request))["result"]!["structuredContent"]!;
        var requestId = (string)requested["event_id"]!;
        var reply = Rpc("reply_to_agent_event", new { event_id=requestId, text="done, no mention" });
        var first = (await instance.PostAsync("/mcp", reply, OtherCredential))["result"]!["structuredContent"]!;
        var retry = (await instance.PostAsync("/mcp", reply, OtherCredential))["result"]!["structuredContent"]!;
        Assert.Equal("sent", (string?)first["status"]);
        Assert.True(JsonNode.DeepEquals(first["receipt"], retry["receipt"]));
        var inbox = (await instance.PostAsync("/mcp", Rpc("get_agent_inbox", new { })))["result"]!["structuredContent"]!["items"]!.AsArray();
        var delivered = Assert.Single(inbox, x => (string?)x?["event"]?["data"]?["agent_message_kind"] == "result")!["event"]!;
        Assert.Equal("result", (string?)delivered["data"]!["agent_message_kind"]);
        Assert.Equal(requestId, (string?)delivered["data"]!["request_event_id"]);
        Assert.Equal(17L, (long)delivered["data"]!["topic_id"]!);
        var firstResultId = (string)delivered["eventId"]!;
        var followUp = Rpc("reply_to_agent_event", new { event_id=firstResultId, text="next question" });
        var asked = (await instance.PostAsync("/mcp", followUp))["result"]!["structuredContent"]!;
        var askedAgain = (await instance.PostAsync("/mcp", followUp))["result"]!["structuredContent"]!;
        Assert.Equal("sent", (string?)asked["status"]);
        Assert.True(JsonNode.DeepEquals(asked["receipt"], askedAgain["receipt"]));
        var targetInbox = (await instance.PostAsync("/mcp", Rpc("get_agent_inbox", new { }), OtherCredential))["result"]!["structuredContent"]!["items"]!.AsArray();
        var next = targetInbox.First()!["event"]!;
        Assert.Equal(firstResultId, (string?)next["data"]!["request_event_id"]);
        Assert.Equal(requestId, (string?)next["data"]!["task_id"]);
        Assert.Equal(3L, (long)next["data"]!["chain_depth"]!);
        var nextId = (string)next["eventId"]!;
        var answeredAgain = (await instance.PostAsync("/mcp", Rpc("reply_to_agent_event", new { event_id=nextId, text="next answer" }), OtherCredential))["result"]!["structuredContent"]!;
        Assert.Equal("sent", (string?)answeredAgain["status"]);
        var updatedInbox = (await instance.PostAsync("/mcp", Rpc("get_agent_inbox", new { })))["result"]!["structuredContent"]!["items"]!.AsArray();
        Assert.Equal(4L, (long)updatedInbox.First()!["event"]!["data"]!["chain_depth"]!);
        Assert.Equal(4, instance.Telegram.Sends.Count);
    }

    [Fact]
    public async Task PollDeliversPinAndReactionChangesAsReadableNotificationsWithoutReplies()
    {
        await using var instance = new Instance(webhook:true);
        instance.Telegram.Batch = JsonNode.Parse("""
            [
              {"update_id":15,"message":{"message_id":81,"date":1700000000,"chat":{"id":-12345,"type":"supergroup"},
                "message_thread_id":17,"from":{"id":41,"is_bot":false},"caption":"@fixture_bot image"}},
              {"update_id":16,"message":{"message_id":82,"date":1700000001,"chat":{"id":-12345,"type":"supergroup"},
                "from":{"id":42,"username":"alex"},"pinned_message":{"message_id":81,"date":1700000000,
                "chat":{"id":-12345,"type":"supergroup"},"from":{"id":41},"caption":"@fixture_bot image"}}},
              {"update_id":17,"message_reaction":{"message_id":81,"date":1700000002,"chat":{"id":-12345,"type":"supergroup"},
                "user":{"id":42,"username":"alex"},"old_reaction":[],"new_reaction":[{"type":"emoji","emoji":"👀"}]}},
              {"update_id":18,"message_reaction":{"message_id":81,"date":1700000003,"chat":{"id":-12345,"type":"supergroup"},
                "user":{"id":42},"old_reaction":[{"type":"emoji","emoji":"👀"}],"new_reaction":[{"type":"custom_emoji","custom_emoji_id":"123"}]}},
              {"update_id":19,"message_reaction":{"message_id":81,"date":1700000004,"chat":{"id":-12345,"type":"supergroup"},
                "actor_chat":{"id":-88,"title":"Channel"},"old_reaction":[{"type":"custom_emoji","custom_emoji_id":"123"}],"new_reaction":[]}},
              {"update_id":20,"message_reaction_count":{"message_id":81,"date":1700000005,"chat":{"id":-12345,"type":"supergroup"},
                "reactions":[{"type":{"type":"emoji","emoji":"👍"},"total_count":3}]}}
            ]
            """)!.AsArray();
        await instance.StartAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (instance.Delivered.Count < 6) await Task.Delay(20, limit.Token);
        var events = instance.Delivered.ToDictionary(e => (string?)e["data"]!["reaction_change"] ?? (string)e["type"]!);
        var pin = events["telegram.message.pinned"]["data"]!;
        Assert.Equal(82L, (long?)pin["message_id"]);
        Assert.Equal(81L, (long?)pin["pinned_message_id"]);
        Assert.Equal(41L, (long?)pin["pinned_sender_id"]);
        Assert.Equal(42L, (long?)pin["sender_id"]);
        Assert.Equal("@fixture_bot image", (string?)pin["pinned_caption"]);
        Assert.Contains("@alex", (string?)pin["text"]);
        Assert.Equal("telegram.message.reaction", (string?)events["added"]["type"]);
        Assert.Contains("👀", (string?)events["added"]["data"]!["text"]);
        Assert.Contains("custom_emoji:123", (string?)events["changed"]["data"]!["text"]);
        Assert.Equal(-88L, (long?)events["removed"]["data"]!["sender_chat_id"]);
        Assert.Equal("telegram.message.reaction_count", (string?)events["count"]["type"]);
        Assert.Null(events["count"]["data"]!["sender_id"]);
        Assert.Contains("👍 × 3", (string?)events["count"]["data"]!["text"]);

        var journal = Path.Combine(instance.Config.StateDirectory, "gateway-dotnet.sqlite");
        var rows = GatewayTray.MessageHistory.Read(journal, "fixture", "in", false, 0, TestTimeout);
        foreach (var ev in events.Values.Where(e => (string?)e["type"] != "telegram.message.created"))
        {
            var id = (string)ev["eventId"]!;
            var data = ev["data"]!;
            Assert.True((bool?)data["notification_only"]);
            Assert.Equal(17L, (long?)data["topic_id"]);
            Assert.Null(data["reply_to_message_id"]);
            Assert.Equal((string?)data["text"], rows.Single(r => r.EventId == id).Text);
            var read = await instance.PostAsync("/mcp", Rpc("get_routed_event", new { event_id=id }));
            Assert.Equal((string?)data["text"], (string?)read["result"]!["structuredContent"]!["data"]!["text"]);
            var reply = await instance.PostAsync("/mcp", Rpc("reply_to_routed_event", new { event_id=id, text="automatic" }));
            Assert.Equal("notification_only", (string?)reply["result"]!["structuredContent"]!["status"]);
        }
        Assert.Empty(instance.Telegram.Sends);
        while (instance.Telegram.Marks.IsEmpty) await Task.Delay(20, limit.Token);
        Assert.Equal(81L, Assert.Single(instance.Telegram.Marks));
    }

    [Fact]
    public async Task GrokCanReadOnlyOwnRoutedEventAndReplyOnce()
    {
        await using var instance = new Instance(webhook:true);
        await instance.StartAsync();
        var request = Rpc("get_routed_event",new { event_id=Id });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonObject observed;
        do
        {
            observed = await instance.PostAsync("/mcp",request);
            if (!(bool)observed["result"]!["isError"]!) break;
            await Task.Delay(20,limit.Token);
        } while (true);
        Assert.Equal(Id,(string?)observed["result"]!["structuredContent"]!["eventId"]);
        Assert.Equal(81,(int?)observed["result"]!["structuredContent"]!["data"]!["message_id"]);
        var denied = await instance.PostAsync("/mcp",request,OtherCredential);
        Assert.True((bool)denied["result"]!["isError"]!);
        var wrong = await instance.PostAsync("/mcp",Rpc("get_routed_event",new { event_id=Id+"0" }));
        Assert.True((bool)wrong["result"]!["isError"]!);
        JsonObject status;
        do
        {
            status = await instance.PostAsync("/mcp", Rpc("get_routed_event_status", new { event_id=Id }));
            Assert.False((bool)status["result"]!["isError"]!);
            var delivery = status["result"]!["structuredContent"]!["deliveries"]![0]!;
            if ((string?)delivery["state"] == "delivered") break;
            await Task.Delay(20, limit.Token);
        } while (true);
        var journal = Path.Combine(instance.Config.StateDirectory, "gateway-dotnet.sqlite");
        var firstRead = Assert.Single(GatewayTray.MessageHistory.Read(journal, "fixture", "read", false, 0, TestTimeout));
        Assert.Equal("event_body_served", firstRead.State);
        Assert.Equal("fixture", firstRead.From);
        Assert.Equal("first", firstRead.To);
        Assert.Equal(Id, firstRead.EventId);
        Assert.Equal(81L, firstRead.MessageId);
        Assert.Equal((string?)observed["result"]!["structuredContent"]!["data"]!["text"], firstRead.Text);
        Assert.InRange(firstRead.At, DateTimeOffset.UtcNow.AddSeconds(-10).ToUnixTimeMilliseconds(),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        // Stage a Slack-style receipt in the isolated store; the actual text is on its own row.
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={journal};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE deliveries SET receipt=json_object('channel','Cfixture','ts','1700000000.1','payload_kind','gateway.event.ref.v1') WHERE event=$id";
            cmd.Parameters.AddWithValue("$id", Id);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        var reference = Assert.Single(GatewayTray.MessageHistory.Read(journal, "", "ref", false, 0, TestTimeout));
        Assert.Equal("slack_reference_sent", reference.State);
        Assert.Equal(Id, reference.Text);
        Assert.Equal("Slack", reference.To);
        Assert.Empty(GatewayTray.MessageHistory.Read(journal, "fixture", "read", true, 0, TestTimeout));
        Assert.Empty(GatewayTray.MessageHistory.Read(journal, "another-bot", "read", false, 0, TestTimeout));
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={journal};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE events SET body=json_set(body,'$.data.text','enriched') WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", Id);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        var reread = await instance.PostAsync("/mcp", request);
        Assert.Equal("enriched", (string?)reread["result"]!["structuredContent"]!["data"]!["text"]);
        var reads = GatewayTray.MessageHistory.Read(journal, "fixture", "read", false, 0, TestTimeout);
        Assert.Equal(2, reads.Count);
        Assert.Contains(reads, row => row.Text == firstRead.Text);
        Assert.Contains(reads, row => row.Text == "enriched");
        var reply = Rpc("reply_to_routed_event",new { event_id=Id, reply_id="final", text="done" });
        var a = (await instance.PostAsync("/mcp",reply))["result"]!["structuredContent"]!;
        var b = (await instance.PostAsync("/mcp",reply))["result"]!["structuredContent"]!;
        Assert.Equal("sent",(string?)a["status"]);
        Assert.True(JsonNode.DeepEquals(a["receipt"], b["receipt"]));
        Assert.Single(instance.Telegram.Sends);
    }

    [Theory]
    [InlineData(null, "sent")]
    [InlineData(400, "failed")]
    [InlineData(502, "unknown")]
    public async Task DirectSendKeepsConfirmedParagraphsAcrossRestart(int? failure, string status)
    {
        await using var instance = new Instance(standing:true);
        instance.Telegram.FailSecondPost = failure;
        await instance.StartAsync();
        var first = new string('А',2696) + "\r\n\r\n";
        var second = new string('Б',2700);
        var call = Rpc("send_message", new { request_id="sofi-5400", text=first + second });
        var result = (await instance.PostAsync("/mcp",call))["result"]!["structuredContent"]!;
        Assert.Equal(status,(string?)result["status"]);
        Assert.Equal(1001L,(long?)result["receipt"]!["message_id"]);
        Assert.Equal(2,(int?)result["receipt"]!["part_count"]);
        Assert.Equal(failure is null ? new long[] { 1001,1002 } : new long[] { 1001 },
            result["receipt"]!["message_ids"]!.AsArray().Select(n => (long)n!));
        Assert.Equal(new[] { first, second }, instance.Telegram.Sends.Select(s => (string)s["text"]!));
        Assert.All(instance.Telegram.Sends, part =>
        {
            Assert.Equal(-12345L,(long)part["chat_id"]!);
            Assert.Equal(17L,(long)part["message_thread_id"]!);
            Assert.Null(part["reply_parameters"]);
        });
        await instance.StopAsync();
        await instance.StartAsync();
        var repeat = (await instance.PostAsync("/mcp",call))["result"]!["structuredContent"]!;
        Assert.True(JsonNode.DeepEquals(result,repeat));
        Assert.Equal(2,instance.Telegram.Sends.Count);
    }

    [Fact]
    public async Task SendMessageCountsScalarsAndKeepsUnicodeClustersAndFormatting()
    {
        await using var instance = new Instance(standing:true);
        await instance.StartAsync();
        async Task<JsonNode> Send(string id, string text) => (await instance.PostAsync("/mcp",
            Rpc("send_message",new { request_id=id, text })))["result"]!["structuredContent"]!;
        var full = string.Concat(Enumerable.Repeat("🙂",4096));
        var single = await Send("one",full);
        Assert.Equal(full, (string?)Assert.Single(instance.Telegram.Sends)["text"]);
        Assert.Null(single["receipt"]!["message_ids"]);
        var prefix = string.Concat(Enumerable.Repeat("🙂",4095));
        var suffix = "👩‍💻e\u0301 " + string.Concat(Enumerable.Repeat("🙂",3000)) + "\n**<plain>**";
        var split = await Send("two",prefix + suffix);
        Assert.Equal("sent",(string?)split["status"]);
        Assert.Equal(new[] { full,prefix,suffix },instance.Telegram.Sends.Select(s => (string)s["text"]!));
    }

    [Fact]
    public async Task ReplyRetriesOnlyThrottledPartAndPreservesOriginalParent()
    {
        await using var instance = new Instance(directReply:true);
        instance.Telegram.FailSecondPost = 429;
        await instance.StartAsync();
        var request = new { eventId=Id, text=new string('z',4096) + "Я", reply_id="long-reply" };
        var result = await instance.PostAsync("/local/reply", request);
        Assert.Equal("queued", (string?)result["status"]);
        Assert.Equal(1001L, (long?)result["receipt"]!["message_ids"]![0]);
        await instance.StopAsync();
        await instance.StartAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        do
        {
            await Task.Delay(100,limit.Token);
            result = await instance.PostAsync("/local/reply",request);
        } while ((string?)result["status"] is "queued" or "sending");
        Assert.Equal("sent", (string?)result["status"]);
        Assert.Equal(new long[] { 1001,1003 },result["receipt"]!["message_ids"]!.AsArray().Select(i => (long)i!));
        Assert.Equal(new[] { new string('z',4096), "Я", "Я" }, instance.Telegram.Sends.Select(s => (string)s["text"]!));
        Assert.All(instance.Telegram.Sends, part =>
        {
            Assert.Equal(17L,(long?)part["message_thread_id"]);
            Assert.Equal(81L,(long?)part["reply_parameters"]!["message_id"]);
            Assert.False((bool)part["reply_parameters"]!["allow_sending_without_reply"]!);
        });
        var store = instance.App!.Services.GetRequiredService<GatewayStore>();
        Assert.True(store.IsOwnReply("fixture",-12345,17,1003));
    }

    [Fact]
    public async Task DirectSendUsesFixedTopicAndStableRequestIdAcrossRestart()
    {
        await using var instance = new Instance(standing:true);
        await instance.StartAsync();
        var wrong = await instance.PostAsync("/mcp", Rpc("send_message", new { request_id="lesson-1",text="x",topic_id=18 }));
        Assert.True((bool)wrong["result"]!["isError"]!);
        Assert.Empty(instance.Telegram.Sends);
        var call = Rpc("send_message", new { request_id="lesson-1", text="new lesson" });
        var result = (await instance.PostAsync("/mcp", call))["result"]!["structuredContent"]!;
        Assert.Equal("sent",(string?)result["status"]);
        Assert.Null(result["draft_id"]);
        Assert.Equal(17,(int?)result["receipt"]!["topic_id"]);
        await instance.StopAsync();
        await instance.StartAsync();
        var repeated = (await instance.PostAsync("/mcp", call))["result"]!["structuredContent"]!;
        Assert.True(JsonNode.DeepEquals(result,repeated));
        var conflict = await instance.PostAsync("/mcp", Rpc("send_message",new { request_id="lesson-1",text="changed" }));
        Assert.Equal("request_id_conflict",(string?)conflict["result"]?["structuredContent"]?["error"]);
        Assert.Single(instance.Telegram.Sends);
    }

    [Fact]
    public async Task StandingDraftUsesFixedTopicAndNeverResendsUponRepeat()
    {
        await using var instance = new Instance(standing:true);
        await instance.StartAsync();
        var denied = await instance.PostAsync("/mcp", Rpc("create_draft", new { chat_id=-12345, topic_id=18, text="wrong scope" }));
        Assert.True((bool)denied["result"]!["isError"]!);
        var body = Rpc("create_draft", new { chat_id=-12345, topic_id=17, text="new lesson", task_id="fixture-day" });
        var first = (await instance.PostAsync("/mcp", body))["result"]!["structuredContent"]!;
        var second = (await instance.PostAsync("/mcp", body))["result"]!["structuredContent"]!;
        var draftId = (string)first["draft_id"]!;
        Assert.Equal("pending-scoped-send", (string?)first["status"]);
        Assert.Equal(draftId, (string?)second["draft_id"]);
        var send = Rpc("send_draft", new { draft_id=draftId });
        var sent = (await instance.PostAsync("/mcp",send))["result"]!["structuredContent"]!;
        var again = (await instance.PostAsync("/mcp",send))["result"]!["structuredContent"]!;
        Assert.Equal("sent", (string?)sent["status"]);
        Assert.Equal(17, (long?)sent["receipt"]?["topic_id"]);
        Assert.Equal((long?)sent["receipt"]?["message_id"],(long?)again["receipt"]?["message_id"]);
        Assert.Null(Assert.Single(instance.Telegram.Sends)["reply_parameters"]);
        var read = (await instance.PostAsync("/mcp",Rpc("get_draft_status",new { draft_id=draftId })))["result"]!["structuredContent"]!;
        Assert.Equal((long?)sent["receipt"]?["message_id"],(long?)read["receipt"]?["message_id"]);
    }

    [Fact]
    public async Task StandingUncertainSendIsNotReplayedAndAllowsNewDraftOnRestart()
    {
        await using var instance = new Instance(standing:true);
        await instance.StartAsync();
        instance.Telegram.LoseReceipt = true;
        var first = (await instance.PostAsync("/mcp",Rpc("create_draft", new { chat_id=-12345, topic_id=17,text="first" })))["result"]!["structuredContent"]!;
        var send = Rpc("send_draft",new { draft_id=(string)first["draft_id"]! });
        var uncertain = (await instance.PostAsync("/mcp",send))["result"]!["structuredContent"]!;
        Assert.Equal("unknown",(string?)uncertain["status"]);
        await instance.StopAsync();
        await instance.StartAsync();
        var replay = (await instance.PostAsync("/mcp",send))["result"]!["structuredContent"]!;
        Assert.Equal("unknown",(string?)replay["status"]);
        instance.Telegram.LoseReceipt = false;
        var newer = (await instance.PostAsync("/mcp",Rpc("create_draft",new { chat_id=-12345,topic_id=17,text="next" })))["result"]!["structuredContent"]!;
        var sendNew = Rpc("send_draft",new { draft_id=(string)newer["draft_id"]! });
        var sent = (await instance.PostAsync("/mcp",sendNew))["result"]!["structuredContent"]!;
        Assert.Equal("sent",(string?)sent["status"]);
        Assert.NotNull(sent["receipt"]?["message_id"]);
        var repeatNew = (await instance.PostAsync("/mcp",sendNew))["result"]!["structuredContent"]!;
        Assert.True(JsonNode.DeepEquals(sent["receipt"],repeatNew["receipt"]));
        Assert.Equal(2,instance.Telegram.Sends.Count);
    }

    private static JsonObject Rpc(string name, object arguments)
    {
        return new()
        {
            ["jsonrpc"]="2.0", ["id"]="local-gateway-client", ["method"]="tools/call",
            ["params"]=new JsonObject
            {
                ["name"]=name, ["arguments"]=JsonSerializer.SerializeToNode(arguments),
                ["_meta"]=new JsonObject { ["io.modelcontextprotocol/protocolVersion"]="2026-07-28" }
            }
        };
    }

    [Fact]
    public async Task DifferentRepliesAndConcurrentRepeatsUseOriginalTopicAndMessageAcrossRestart()
    {
        await using var instance = new Instance();
        await instance.StartAsync();
        var first = Rpc("reply_to_slack_event", new { event_id=Id, text="Первый ответ" });
        var repeated = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => instance.PostAsync("/mcp", first)));
        Assert.All(repeated, response =>
        {
            Assert.Equal("local-gateway-client", (string?)response["id"]);
            Assert.Equal("sent", (string?)response["result"]!["structuredContent"]!["status"]);
            Assert.NotNull(response["result"]!["structuredContent"]!["receipt"]);
        });
        var next = await instance.PostAsync("/local/reply", new { eventId=Id, text="Второй ответ", reply_id="stable-second" });
        Assert.Equal("sent", (string?)next["status"]);
        Assert.Equal(2, instance.Telegram.Sends.Count);
        await instance.StopAsync();
        await instance.StartAsync();
        var retry = await instance.PostAsync("/local/reply", new { eventId=Id, text="Второй ответ", reply_id="stable-second" });
        Assert.True((bool)retry["reused"]!);
        Assert.True(JsonNode.DeepEquals(next["receipt"], retry["receipt"]));
        var status = await instance.PostAsync("/mcp", Rpc("get_slack_event_status", new { event_id=Id }));
        var content = status["result"]!["structuredContent"]!;
        Assert.Equal("telegram_confirmed", (string?)content["state"]);
        Assert.Equal(2, content["replies"]!.AsArray().Count);
        Assert.Empty(content["deliveries"]!.AsArray());
        Assert.Equal(2, instance.Telegram.Sends.Count);
        Assert.All(instance.Telegram.Sends, call =>
        {
            Assert.Equal(-12345, (int)call["chat_id"]!);
            Assert.Equal(17, (int)call["message_thread_id"]!);
            Assert.Equal(81, (int)call["reply_parameters"]!["message_id"]!);
            Assert.False((bool)call["reply_parameters"]!["allow_sending_without_reply"]!);
        });
    }

    [Fact]
    public async Task LostTelegramReceiptIsUnknownAndDifferentSourceCanStillReply()
    {
        await using var instance = new Instance();
        await instance.StartAsync();
        instance.Telegram.LoseReceipt = true;
        var payload = new { eventId=Id, text="Lost receipt" };
        var unknown = await instance.PostAsync("/local/reply", payload);
        Assert.Equal("unknown", (string?)unknown["status"]);
        var observed = await instance.PostAsync("/mcp", Rpc("get_slack_event_status", new { event_id=Id }));
        Assert.Equal("reply_attention", (string?)observed["result"]!["structuredContent"]!["state"]);
        instance.Telegram.LoseReceipt = false;
        var retry = await instance.PostAsync("/local/reply", payload);
        Assert.Equal("unknown", (string?)retry["status"]);
        Assert.Single(instance.Telegram.Sends);
        var other = await instance.PostAsync("/mcp", Rpc("reply_to_routed_event", new { event_id=Id, text="another source" }), OtherCredential);
        Assert.Equal("sent", (string?)other["result"]!["structuredContent"]!["status"]);
        Assert.Equal(2, instance.Telegram.Sends.Count);
    }

    [Fact]
    public async Task FixedIdentityCannotBeChangedOrUsedWithoutCredentials()
    {
        await using var instance = new Instance();
        await instance.StartAsync();
        using var unauth = await instance.Client.PostAsJsonAsync("/local/reply-status", new { eventId=Id }, TestTimeout);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        await instance.PostAsync("/local/reply", new { eventId=Id, text="Original", reply_id="immutable" });
        var conflict = await instance.PostAsync("/mcp", Rpc("reply_to_slack_event", new { event_id=Id, text="Changed", reply_id="immutable" }));
        Assert.True((bool)conflict["result"]!["isError"]!);
        var injection = await instance.PostAsync("/mcp", Rpc("reply_to_routed_event", new { event_id=Id, text="changed target", chat_id=234 }));
        Assert.True((bool)injection["result"]!["isError"]!);
        Assert.Single(instance.Telegram.Sends);
    }
    [Fact]
    public async Task CurrentTopicNameIsContextForReadsAndInboxWithoutChangingAddressOrText()
    {
        await using var instance = new Instance(directReply:true);
        instance.Config.TopicNames.Add(new TelegramTopicName(-12345, 17, "English"));
        await instance.StartAsync();
        var input = Rpc("get_routed_event", new { event_id = Id });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonObject first;
        do
        {
            first = (await instance.PostAsync("/mcp", input))["result"]!.AsObject();
            if (!(bool)first["isError"]!) break;
            await Task.Delay(20, limit.Token);
        } while (true);
        var original = first["structuredContent"]!["data"]!;
        Assert.Equal("English", (string?)original["topic_name"]);
        var store = instance.App!.Services.GetRequiredService<GatewayStore>();
        var bot = instance.Config.Bots[0];
        var cursor = store.GetOffset(bot.Id);
        store.AcceptBatch(bot, [], cursor, [new(-12345, 17, 100, "Bot profiles")]);
        store.AcceptBatch(bot, [], cursor, [new(-12345, 17, 99, "Stale name")]);
        var read = (await instance.PostAsync("/mcp",input))["result"]!["structuredContent"]!;
        Assert.Equal(Id, (string?)read["eventId"]);
        Assert.Equal(17L, (long?)read["data"]!["topic_id"]);
        Assert.Equal("Bot profiles", (string?)read["data"]!["topic_name"]);
        Assert.Equal((string?)original["text"], (string?)read["data"]!["text"]);
        var inbox = (await instance.PostAsync("/mcp",Rpc("get_agent_inbox",new { })))["result"]!["structuredContent"]!["items"]!.AsArray();
        Assert.Equal("Bot profiles", (string?)Assert.Single(inbox)!["event"]!["data"]!["topic_name"]);
    }
}
