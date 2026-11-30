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
        public bool LoseReceipt { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://api.telegram.org", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var data = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
            object result;
            switch (request.RequestUri.Segments.Last())
            {
                case "getMe": result = new { id=555, is_bot=true, username="fixture_bot" }; break;
                case "getWebhookInfo": result = new { url="" }; break;
                case "getChat": result = new { id=-12345, type="supergroup" }; break;
                case "getChatMember": result = new { user=new { id=555 }, status="member" }; break;
                case "getUpdates":
                    result = (long)data!["offset"]! < 21 ? new[] { new { update_id=20, message=new
                    {
                        message_id=81, date=1700000000, chat=new { id=-12345, type="supergroup" },
                        from=new { id=41, is_bot=false }, message_thread_id=17, text="@fixture_bot test 🌍"
                    } } } : Array.Empty<object>();
                    break;
                case "sendMessage":
                    Sends.Enqueue(data!);
                    await Task.Delay(30, ct);
                    if (LoseReceipt) throw new HttpRequestException("fixture lost response");
                    result = new { chat=new { id=-12345 }, message_thread_id=17, message_id=1000+Sends.Count,
                        reply_to_message=new { message_id=81 } };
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
        public HttpClient Client { get; } = new(new HttpClientHandler { UseProxy=false, AllowAutoRedirect=false });
        public Instance()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            Environment.SetEnvironmentVariable(stem + "_BOT", "555:TEST");
            Environment.SetEnvironmentVariable(stem + "_REPLY", Credential);
            Environment.SetEnvironmentVariable(stem + "_OTHER", OtherCredential);
            Config = new GatewayConfig { Port=port, StateDirectory=temp.FullName, Bots=[
                new BotConfig { Id="fixture", TokenEnv=stem + "_BOT", Polling=true, ReplySources=[
                    new("first", stem + "_REPLY"), new("second", stem + "_OTHER")], Options=JsonNode.Parse("""
                    {"username":"fixture_bot","scopes":[{"chat_id":-12345,"topic_id":17}],"allowed_sender_ids":[41]}
                    """)!.AsObject() }
            ] };
            Client.BaseAddress = new Uri(Config.ApiBase);
            Client.Timeout = TimeSpan.FromSeconds(10);
        }
        public async Task StartAsync()
        {
            App = GatewayApp.Build(Config, services => services.AddSingleton(_ => new HttpClient(Telegram, disposeHandler:false)));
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
            foreach (var suffix in new[] { "_BOT","_REPLY","_OTHER" }) Environment.SetEnvironmentVariable(stem + suffix, null);
            temp.Delete(true);
        }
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
}
