using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace TelegramGateway.Tests;

public sealed class AgentFanoutTests
{
    private const long Group = -12345;
    private const int Topic = 159;

    [Fact]
    public async Task OnePostFansOutToExplicitAndMentionedRecipientsExactlyOnce()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();

        var request = new { targets = new[] { "beta", "alpha", "@alpha_bot" },
            request_id = "fanout", topic_id = Topic, text = "For @BETA_BOT; @outside_bot is not an implicit allowed destination." };
        // A registered bot outside the shared scope cannot be addressed as part of this fanout.
        var denied = await fixture.Call("sender", "send_agent_message", request);
        Assert.True((bool)denied["isError"]!);
        Assert.Empty(fixture.Transport.Sends);

        var text = "Please compare @BETA_BOT, @alpha_bot and @BETA_BOT.";
        var sent = Data(await fixture.Call("sender", "send_agent_message", new
        {
            targets = new[] { "beta", "alpha", "@alpha_bot" }, request_id = "fanout", topic_id = Topic, text
        }));
        Assert.Equal("sent", (string?)sent["status"]);
        Assert.Null(sent["event_id"]); // caller must use the per-recipient IDs
        var mid = (long)sent["receipt"]!["message_id"]!;
        var recipients = sent["recipients"]!.AsArray();
        Assert.Equal(new[] { "alpha_bot", "beta_bot" }, recipients.Select(n => (string?)n!["target"]));
        Assert.Single(fixture.Transport.Sends);
        Assert.StartsWith("Для @alpha_bot, @beta_bot:\n", (string)fixture.Transport.Sends.Single()["text"]!);

        var repeated = Data(await fixture.Call("sender", "send_agent_message", new
        {
            targets = new[] { "alpha", "beta" }, request_id = "fanout", topic_id = Topic, text
        }));
        Assert.True(JsonNode.DeepEquals(sent["receipt"], repeated["receipt"]));
        Assert.True(JsonNode.DeepEquals(sent["recipients"], repeated["recipients"]));
        Assert.Single(fixture.Transport.Sends);

        foreach (var target in new[] { "alpha", "beta" })
        {
            var result = Data(await fixture.Call(target, "get_agent_inbox", new { }));
            var captured = Assert.Single(result["items"]!.AsArray(), n => (long?)n?["event"]?["data"]?["message_id"] == mid)!["event"]!;
            Assert.Equal(mid, (long)captured["data"]!["message_id"]!);
            Assert.Equal(Topic, (int)captured["data"]!["topic_id"]!);
            Assert.Equal(target, (string?)captured["data"]!["agent_recipient"]);
            Assert.Equal(text, (string?)captured["data"]!["text"]);
            Assert.Equal((string?)recipients.Single(n => (string?)n!["target"] == target + "_bot")!["event_id"],
                (string?)captured["eventId"]);
        }
        var outsiders = Data(await fixture.Call("outside", "get_agent_inbox", new { }));
        Assert.DoesNotContain(outsiders["items"]!.AsArray(),
            n => (long?)n?["event"]?["data"]?["message_id"] == mid);

        foreach (var target in new[] { "alpha", "beta" })
        {
            var targetEventId = (string)recipients.Single(n => (string?)n!["target"] == target + "_bot")!["event_id"]!;
            var reply = Data(await fixture.Call(target, "reply_to_agent_event",
                new { event_id = targetEventId, text = "Reply from " + target }));
            Assert.Equal("sent", (string?)reply["status"]);
        }
        var returned = Data(await fixture.Call("sender", "get_agent_inbox", new { }))["items"]!.AsArray()
            .Where(n => (long?)n?["event"]?["data"]?["reply_to_message_id"] == mid).ToArray();
        Assert.Equal(new[] { "alpha", "beta" }, returned.Select(n => (string?)n!["event"]!["data"]!["agent_sender"])
            .OrderBy(x => x, StringComparer.Ordinal));
        Assert.Single(returned.Select(n => (string?)n!["event"]!["data"]!["task_id"]).Distinct());
        Assert.All(returned, n => Assert.Equal(mid, (long)n!["event"]!["data"]!["reply_to_message_id"]!));
        Assert.Equal(3, fixture.Transport.Sends.Count);

        var mentionsOnly = Data(await fixture.Call("sender", "send_agent_message", new
        {
            request_id = "mentions-only", topic_id = Topic, text = "@alpha_bot, @beta_bot: hello"
        }));
        Assert.Equal(2, mentionsOnly["recipients"]!.AsArray().Count);
        Assert.Equal(4, fixture.Transport.Sends.Count);
    }

    [Fact]
    public async Task MultipartAgentExchangeKeepsOneRequestAndOneResult()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        fixture.Transport.EchoSecond = true;
        var text = new string('а',5400) + " @alpha_bot";
        var call = new { target="alpha", topic_id=Topic, request_id="long", text };
        var request = Data(await fixture.Call("sender","send_agent_message",call));
        Assert.Equal(new long[] { 101,102 },request["receipt"]!["message_ids"]!.AsArray().Select(m => (long)m!));
        Assert.Equal("Для @alpha_bot:\n" + text,string.Concat(fixture.Transport.Sends.Select(s => (string)s["text"]!)));
        await fixture.Call("sender","send_agent_message",call);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (fixture.AlphaOffset < 12) await Task.Delay(20, timeout.Token);
        var incoming = Assert.Single(Data(await fixture.Call("alpha","get_agent_inbox",new { }))["items"]!.AsArray())!["event"]!;
        Assert.Equal(text,(string?)incoming["data"]!["text"]);
        var answer = new { event_id=(string)incoming["eventId"]!, text=new string('б',8300) };
        var reply = Data(await fixture.Call("alpha","reply_to_agent_event",answer));
        Assert.Equal(new long[] { 103,104,105 },reply["receipt"]!["message_ids"]!.AsArray().Select(m => (long)m!));
        await fixture.Call("alpha","reply_to_agent_event",answer);
        Assert.Equal(5,fixture.Transport.Sends.Count);
        Assert.All(fixture.Transport.Sends.Skip(2), p => Assert.Equal(101L,(long?)p["reply_parameters"]!["message_id"]));
        var result = Assert.Single(Data(await fixture.Call("sender","get_agent_inbox",new { }))["items"]!.AsArray())!["event"]!["data"]!;
        Assert.Equal(answer.text,(string?)result["text"]);
        Assert.Equal(answer.event_id,(string?)result["request_event_id"]);
        Assert.Equal(2,(int?)result["chain_depth"]);
        Assert.Equal(Topic,(int?)result["topic_id"]);
    }

    [Fact]
    public async Task InboxReturnsLatestTwoThousandAddressedEventsAndSupportsSmallerLimit()
    {
        await using var fixture = new Fixture();
        await fixture.StartAsync();
        fixture.SeedInbox(2001);
        var all = Data(await fixture.Call("sender", "get_agent_inbox", new { }))["items"]!.AsArray();
        Assert.Equal(2000, all.Count);
        Assert.Equal(2001L, (long)all[0]!["event"]!["data"]!["message_id"]!);
        Assert.Equal(2L, (long)all[^1]!["event"]!["data"]!["message_id"]!);
        var recent = Data(await fixture.Call("sender", "get_agent_inbox", new { limit = 3 }))["items"]!.AsArray();
        Assert.Equal(3, recent.Count);
        Assert.Empty(Data(await fixture.Call("alpha", "get_agent_inbox", new { }))["items"]!.AsArray());
        var invalid = await fixture.Call("sender", "get_agent_inbox", new { limit = 2001 });
        Assert.True((bool)invalid["isError"]!);
    }

    private static JsonNode Data(JsonNode response) => response["structuredContent"]!;

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo state = Directory.CreateTempSubdirectory("gateway-agent-fanout-");
        private readonly string prefix = "GATEWAY_FANOUT_" + Guid.NewGuid().ToString("N");
        private readonly Dictionary<string, string> env = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> credentials = new(StringComparer.Ordinal);
        internal readonly TelegramMock Transport = new();
        private readonly HttpClient client = new(new HttpClientHandler { UseProxy=false });
        private WebApplication? app;

        private BotConfig Bot(string id, int numericId, long chat)
        {
            var cred = "fanout-test-" + Guid.NewGuid().ToString("N");
            credentials[id] = cred;
            var telegramEnv = prefix + "_" + id + "_telegram";
            var localEnv = prefix + "_" + id + "_local";
            env[telegramEnv] = numericId + ":TEST";
            env[localEnv] = cred;
            Transport.Usernames[numericId] = id + "_bot";
            return new BotConfig
            {
                Id=id, TokenEnv=telegramEnv, ReplyTokenEnv=localEnv,
                Options=new JsonObject { ["username"]=id + "_bot", ["expected_bot_id"]=(long)numericId,
                    ["scopes"]=new JsonArray(new JsonObject { ["chat_id"]=chat }) }
            };
        }

        public async Task StartAsync()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var bots = new[] { Bot("sender",551,Group), Bot("alpha",552,Group), Bot("beta",553,Group), Bot("outside",554,-98765) };
            foreach (var (name, value) in env) Environment.SetEnvironmentVariable(name,value);
            var cfg = new GatewayConfig { Port=port, StateDirectory=state.FullName, Bots=[.. bots] };
            app = GatewayApp.Build(cfg, services => services.AddSingleton(_ => new HttpClient(Transport, disposeHandler:false)));
            client.BaseAddress = new Uri(cfg.ApiBase);
            await app.StartAsync();
        }

        public long AlphaOffset => app!.Services.GetRequiredService<GatewayStore>().GetOffset("alpha");

        public void SeedInbox(int count)
        {
            var bot = app!.Services.GetRequiredService<GatewayConfig>().Bots.Single(x => x.Id == "sender");
            var entries = Enumerable.Range(1, count).Select(i => new JsonObject
            {
                ["eventId"] = $"bot:sender_bot:tg-{Group}-{Topic}-{i}",
                ["type"] = "telegram.message.created",
                ["data"] = new JsonObject
                {
                    ["chat_id"] = Group, ["topic_id"] = (long)Topic, ["message_id"] = (long)i,
                    ["provenance"] = "human", ["sender_id"] = 42L, ["text"] = "Fixture"
                }
            }).ToArray();
            app.Services.GetRequiredService<GatewayStore>().AcceptBatch(bot, entries, 0);
        }

        public async Task<JsonNode> Call(string bot, string tool, object args)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials[bot]);
            request.Content = JsonContent.Create(new { jsonrpc="2.0", id=1, method="tools/call",
                @params=new { name=tool, arguments=args } });
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!["result"]!;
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
            foreach (var name in env.Keys) Environment.SetEnvironmentVariable(name,null);
            state.Delete(true);
        }
    }

    private sealed class TelegramMock : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<JsonObject> Sends = new();
        internal readonly Dictionary<int, string> Usernames = new();
        internal bool EchoSecond;
        private readonly TaskCompletionSource echo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int lastId = 100;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var bot = int.Parse(uri.Segments[1].Substring(3,3), System.Globalization.CultureInfo.InvariantCulture);
            var body = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
            if (uri.Segments.Last() == "sendMessage")
            {
                Sends.Enqueue(body!);
                if (EchoSecond && Sends.Count == 2) await echo.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
            }
            if (uri.Segments.Last() == "getUpdates" && bot == 552 && EchoSecond && Sends.Count == 2 &&
                (long)body!["offset"]! < 12)
            {
                var update = new { update_id=11, message=new { message_id=102, message_thread_id=Topic,
                    chat=new { id=Group,type="supergroup" }, from=new { id=551,is_bot=true,username="sender_bot" },
                    date=1700000000, text=(string)Sends.Last()["text"]! } };
                echo.SetResult();
                return new(HttpStatusCode.OK) { Content=JsonContent.Create(new { ok=true,result=new[]{update} }) };
            }
            object result = uri.Segments.Last() switch
            {
                "getMe" => new { id=bot, is_bot=true, username=Usernames[bot] },
                "getWebhookInfo" => new { url="" },
                "getChat" => new { id=(long)body!["chat_id"]!, type="supergroup" },
                "getChatMember" => new { user=new { id=(long)body!["user_id"]! }, status="member" },
                "getUpdates" => Array.Empty<object>(),
                "sendMessage" => new { chat=new { id=(long)body!["chat_id"]! }, message_thread_id=(long?)body["message_thread_id"],
                    message_id=Interlocked.Increment(ref lastId) },
                _ => throw new InvalidOperationException("Unexpected Telegram call")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content=JsonContent.Create(new { ok=true, result }) };
        }
    }
}
