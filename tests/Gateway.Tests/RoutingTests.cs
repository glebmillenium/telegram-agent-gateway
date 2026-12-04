using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramGateway;

namespace Gateway.Tests;

public sealed class RoutingTests
{
    private sealed class TempState : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("tgnet-routing-test-");
        internal string Path => directory.FullName;
        public void Dispose() => directory.Delete(true);
    }

    private sealed class StubAdapter(string type, Func<DeliveryContext, RouteResult>? deliver = null) : IRouteAdapter
    {
        public string Type => type;
        public ConcurrentQueue<DeliveryContext> Calls { get; } = new();
        public Task<RouteResult> DeliverAsync(DeliveryContext context, CancellationToken ct)
        {
            Calls.Enqueue(context);
            return Task.FromResult(deliver?.Invoke(context) ?? new RouteResult(new() { ["accepted"] = true }));
        }
    }

    private sealed class CallbackFixture : HttpMessageHandler
    {
        public List<JsonObject> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("http://127.0.0.1:18876/local/reply", request.RequestUri!.AbsoluteUri);
            Calls.Add((await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { status = "sent", receipt = new { message_id = 150 } })
            };
        }
    }

    private static RouteConfig Route(string id, string type, JsonObject? options = null) =>
        new() { Id = id, Type = type, Options = options ?? new JsonObject() };

    private static GatewayConfig Config(TempState state, params RouteConfig[] routes)
    {
        var bot = new BotConfig
        {
            Id = "fixture", TokenEnv = "TGNET_UNUSED_FIXTURE_BOT", Routes = routes.ToList(),
            Options = JsonNode.Parse("""
                {"username":"fixture_bot","scopes":[{"chat_id":-1901,"topic_id":7}],"allowed_sender_ids":[42]}
                """)!.AsObject()
        };
        return new GatewayConfig { Bots = [bot], StateDirectory = state.Path, Port = 18876 };
    }

    private static TelegramBatch Batch(BotConfig bot)
    {
        var scope = bot.Options["scopes"]![0]!;
        var update = new JsonObject
        {
            ["update_id"] = 27, ["message"] = new JsonObject
            {
                ["message_id"] = 51, ["date"] = 1710000000,
                ["message_thread_id"] = scope["topic_id"]!.DeepClone(),
                ["from"] = new JsonObject { ["id"] = bot.Options["allowed_sender_ids"]![0]!.DeepClone(), ["is_bot"] = false },
                ["chat"] = new JsonObject { ["id"] = scope["chat_id"]!.DeepClone(), ["type"] = "supergroup" },
                ["text"] = $"@{bot.Options["username"]} входящее сообщение"
            }
        };
        return TelegramIngress.Normalize(bot, new JsonArray(update), 0, (_, _, _) => false);
    }

    private static RouteWorker Worker(GatewayConfig config, GatewayStore store, HttpClient callback, params IRouteAdapter[] adapters) =>
        new(config, store, adapters, new LocalReplyClient(callback), NullLogger<RouteWorker>.Instance);

    private static string ExamplePath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var file = System.IO.Path.Combine(dir.FullName, "gateway.example.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("Expected gateway.example.json in the test output or checkout.");
    }

    private static string Accept(GatewayStore store, BotConfig bot)
    {
        var batch = Batch(bot);
        store.AcceptBatch(bot, batch.Events, batch.NextOffset);
        return (string)Assert.Single(batch.Events)["eventId"]!;
    }

    private static JsonObject Delivery(GatewayStore store, string id, string route) =>
        store.Status(id)["deliveries"]!.AsArray().OfType<JsonObject>().Single(d => (string?)d["destination_id"] == route);

    [Fact]
    public void FlatRoutesKeepFingerprintsOfLegacyRoutes()
    {
        using var dir = new TempState();
        var legacy = Path.Combine(dir.Path, "legacy.json");
        var flat = Path.Combine(dir.Path, "flat.json");
        const string slack = """
            {"id":"slack_route","type":"slack","options":{"channel":"GTEST01","app_id":"ATEST01","bot_id":"BTEST01","token_env":"TG_TEST_SLACK"}}
            """;
        const string webhook = """
            {"id":"webhook_route","type":"webhook","options":{"url":"https://example.test/task","authorization_env":"TEST_AUTH","max_attempts":1,"accept_status":"200"}}
            """;
        const string codex = """
            {"id":"codex_route","type":"codex","options":{"executable":"test-command","timeout_seconds":30}}
            """;
        string ConfigWithRoutes(string routes) => $$"""
            {"bots":[{"id":"test","tokenEnv":"TG_TEST_TOKEN","username":"fixture_bot","scopes":[{"chat_id":-1000000000001}],"routes":[{{routes}}]}]}
            """;
        var legacyRoutes = string.Join(",", slack, webhook, codex);
        var flatRoutes = string.Join(",",
            """{"id":"slack_route","type":"slack","channel":"GTEST01","app_id":"ATEST01","bot_id":"BTEST01","token_env":"TG_TEST_SLACK"}""",
            """{"id":"webhook_route","type":"webhook","url":"https://example.test/task","authorization_env":"TEST_AUTH","max_attempts":1,"accept_status":"200"}""",
            """{"id":"codex_route","type":"codex","executable":"test-command","timeout_seconds":30}""");
        File.WriteAllText(legacy, ConfigWithRoutes(legacyRoutes));
        File.WriteAllText(flat, ConfigWithRoutes(flatRoutes));
        var oldBot = Assert.Single(GatewayConfig.Load(legacy, false).Bots);
        var newBot = Assert.Single(GatewayConfig.Load(flat, false).Bots);
        Assert.Equal(oldBot.Fingerprint(), newBot.Fingerprint());
        Assert.Equal(1, newBot.Routes[1].MaxAttempts);
        Assert.Equal(30, newBot.Routes[2].TimeoutSeconds);

        File.WriteAllText(flat, ConfigWithRoutes("""{"id":"mixed","type":"webhook","options":{},"url_env":"TEST_URL"}"""));
        Assert.Throws<InvalidDataException>(() => GatewayConfig.Load(flat, false));
        File.WriteAllText(flat, ConfigWithRoutes("""{"id":"typo","type":"webhook","urll_env":"TEST_URL"}"""));
        Assert.Throws<System.Text.Json.JsonException>(() => GatewayConfig.Load(flat, false));
    }

    [Fact]
    public void TopicBoundSlackRouteCannotReceiveOtherTopics()
    {
        using var dir = new TempState();
        var slack = new RouteConfig { Id = "slack_only", Type = "slack", TopicId = 131 };
        var other = Route("local", "codex");
        var config = Config(dir, slack, other);
        var bot = Assert.Single(config.Bots);
        using var store = new GatewayStore(config);
        var id = Accept(store, bot);
        Assert.NotNull(store.Event(id));
        Assert.Null(store.ClaimDelivery(bot.Id, slack.Id));
        Assert.NotNull(store.ClaimDelivery(bot.Id, other.Id));
    }

    [Fact]
    public void VerifiedSlackReplyWaitsForReceiptAndCannotBeReplaced()
    {
        using var dir = new TempState();
        var route = Route("slack_verified", "slack");
        var config = Config(dir, route);
        var bot = Assert.Single(config.Bots);
        using var store = new GatewayStore(config);
        var id = Accept(store, bot);
        Assert.Equal("awaiting_verified_slack_receipt", Assert.Throws<ApiError>(() =>
            store.ReserveReply(id, "kira", "verified_slack_reply", "First", route.Id)).Message);
        Assert.NotNull(store.ClaimDelivery(bot.Id, route.Id));
        store.FinishDelivery(id, route.Id, "delivered",
            new JsonObject { ["channel"] = "CZTEST", ["ts"] = "1700000000.000001" }, null);
        Assert.True(store.ReserveReply(id, "kira", "verified_slack_reply", "First", route.Id));
        Assert.False(store.ReserveReply(id, "kira", "verified_slack_reply", "First", route.Id));
        Assert.Equal("reply_id_conflict", Assert.Throws<ApiError>(() =>
            store.ReserveReply(id, "kira", "verified_slack_reply", "Changed", route.Id)).Message);
        Assert.Equal("reply_id_conflict", Assert.Throws<ApiError>(() =>
            store.ReserveReply(id, "kira", "another_key", "Changed", route.Id)).Message);
    }

    [Fact]
    public async Task KiraExampleRoutesAcceptedTelegramMessageOnlyToSlack()
    {
        using var dir = new TempState();
        var config = GatewayConfig.Load(ExamplePath());
        config.StateDirectory = dir.Path;
        var bot = config.Bots.Single(b => b.Id == "kira");
        Assert.False(JsonNode.Parse(File.ReadAllText(ExamplePath()))!["bots"]!.AsArray()[0]!.AsObject().ContainsKey("polling"));
        var route = Assert.Single(bot.Routes);
        Assert.Equal("slack", route.Type);
        using var store = new GatewayStore(config);
        using var callback = new HttpClient(new CallbackFixture());
        var slack = new StubAdapter("slack");
        var webhook = new StubAdapter("webhook");
        var codex = new StubAdapter("codex");
        using var worker = Worker(config, store, callback, slack, webhook, codex);
        var id = Accept(store, bot);
        Assert.True(await worker.DispatchOnceAsync(bot, route, CancellationToken.None));
        Assert.False(await worker.DispatchOnceAsync(bot, route, CancellationToken.None));
        Assert.Equal(id, (string?)Assert.Single(slack.Calls).Event["eventId"]);
        Assert.Empty(codex.Calls);
        Assert.Empty(webhook.Calls);
        Assert.Single(store.Status(id)["deliveries"]!.AsArray());
    }

    [Fact]
    public async Task ReplayedUpdateFansOutOnceAndOnlyTheRateLimitedDestinationRetries()
    {
        using var dir = new TempState();
        var retryRoute = Route("first_webhook", "webhook", new() { ["retry_seconds"] = 1 });
        var config = Config(dir, retryRoute, Route("slack_room", "slack"), Route("second_webhook", "webhook"), Route("local", "codex"));
        var bot = config.Bots.Single();
        using var store = new GatewayStore(config);
        var id = Accept(store, bot);
        Assert.Equal(id, Accept(store, bot));
        Assert.Equal(28, store.GetOffset(bot.Id));
        var attempts = 0;
        var retryInterval = new Stopwatch();
        var webhook = new StubAdapter("webhook", context =>
        {
            if (context.Route.Id == retryRoute.Id && ++attempts == 1)
            {
                retryInterval.Start();
                throw new RouteDeliveryException("retryable", "fixture_rate_limit", TimeSpan.FromSeconds(1));
            }
            if (context.Route.Id == retryRoute.Id) retryInterval.Stop();
            return new RouteResult(new() { ["accepted"] = true });
        });
        var slack = new StubAdapter("slack");
        var codex = new StubAdapter("codex");
        using var callback = new HttpClient(new CallbackFixture());
        using var worker = Worker(config, store, callback, slack, webhook, codex);
        foreach (var route in bot.Routes)
            Assert.True(await worker.DispatchOnceAsync(bot, route, CancellationToken.None));

        var firstRound = store.Status(id)["deliveries"]!.AsArray();
        Assert.Equal(4, firstRound.Count);
        Assert.Equal(3, firstRound.Count(d => (string?)d!["state"] == "delivered"));
        Assert.Equal("queued", (string?)Delivery(store, id, retryRoute.Id)["state"]);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!await worker.DispatchOnceAsync(bot, retryRoute, limit.Token))
            await Task.Delay(50, limit.Token);
        foreach (var route in bot.Routes)
            Assert.False(await worker.DispatchOnceAsync(bot, route, limit.Token));

        var deliveries = webhook.Calls.Concat(slack.Calls).Concat(codex.Calls).ToList();
        Assert.Equal(5, deliveries.Count);
        Assert.All(deliveries, d => Assert.True(JsonNode.DeepEquals(d.Event, store.Event(id)!.Envelope)));
        Assert.Equal(4, deliveries.Select(d => d.DeliveryId).Distinct().Count());
        var retries = webhook.Calls.Where(d => d.Route.Id == retryRoute.Id).ToList();
        Assert.Equal(2, retries.Count);
        Assert.True(retryInterval.Elapsed >= TimeSpan.FromMilliseconds(990));
        Assert.Equal(retries[0].DeliveryId, retries[1].DeliveryId);
        Assert.Single(webhook.Calls, d => d.Route.Id == "second_webhook");
        Assert.Single(slack.Calls);
        Assert.Single(codex.Calls);
        Assert.All(store.Status(id)["deliveries"]!.AsArray(), d => Assert.Equal("delivered", (string?)d!["state"]));
    }

    [Fact]
    public async Task RestartResumesOnlyQueuedDestinationAndRetainsUnconfirmedAttempt()
    {
        using var dir = new TempState();
        var done = Route("slack", "slack");
        var interrupted = Route("interrupted_hook", "webhook");
        var pending = Route("waiting_hook", "webhook");
        var config = Config(dir, done, interrupted, pending);
        var bot = config.Bots.Single();
        var slack = new StubAdapter("slack");
        var webhook = new StubAdapter("webhook");
        using var callback = new HttpClient(new CallbackFixture());
        string id;
        using (var first = new GatewayStore(config))
        {
            id = Accept(first, bot);
            using var worker = Worker(config, first, callback, slack, webhook);
            await worker.DispatchOnceAsync(bot, done, CancellationToken.None);
            Assert.NotNull(first.ClaimDelivery(bot.Id, interrupted.Id));
        }
        using var reopened = new GatewayStore(config);
        using var next = Worker(config, reopened, callback, slack, webhook);
        Assert.False(await next.DispatchOnceAsync(bot, done, CancellationToken.None));
        Assert.False(await next.DispatchOnceAsync(bot, interrupted, CancellationToken.None));
        Assert.True(await next.DispatchOnceAsync(bot, pending, CancellationToken.None));
        Assert.Equal("unknown", (string?)Delivery(reopened, id, interrupted.Id)["state"]);
        Assert.Equal("interrupted", (string?)Delivery(reopened, id, interrupted.Id)["error"]);
        Assert.Equal("delivered", (string?)Delivery(reopened, id, pending.Id)["state"]);
        Assert.Equal(pending.Id, Assert.Single(webhook.Calls).Route.Id);
        Assert.Single(slack.Calls);
        Assert.Equal(28, reopened.GetOffset(bot.Id));
    }

    private sealed class SlowWebhook : IRouteAdapter
    {
        public string Type => "webhook";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<RouteResult> DeliverAsync(DeliveryContext context, CancellationToken ct)
        {
            Started.SetResult();
            await Finished.Task.WaitAsync(ct);
            throw new RouteDeliveryException("rejected", "fixture_rejected");
        }
    }

    [Fact]
    public async Task RunningWorkerDeliversSlackWithoutWaitingForFailingWebhook()
    {
        using var dir = new TempState();
        var slow = Route("slow_hook", "webhook");
        var fast = Route("room", "slack");
        var config = Config(dir, slow, fast);
        using var store = new GatewayStore(config);
        var id = Accept(store, config.Bots.Single());
        var webhook = new SlowWebhook();
        var slack = new StubAdapter("slack");
        using var client = new HttpClient(new CallbackFixture());
        using var worker = Worker(config, store, client, webhook, slack);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await worker.StartAsync(limit.Token);
        try
        {
            await webhook.Started.Task.WaitAsync(limit.Token);
            while ((string?)Delivery(store, id, fast.Id)["state"] != "delivered")
                await Task.Delay(25, limit.Token);
            Assert.Equal("delivering", (string?)Delivery(store, id, slow.Id)["state"]);
            webhook.Finished.SetResult();
            while ((string?)Delivery(store, id, slow.Id)["state"] != "rejected")
                await Task.Delay(25, limit.Token);
            Assert.Single(slack.Calls);
        }
        finally
        {
            webhook.Finished.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RestartSubmitsPersistedCodexAnswerWithoutRunningCodexTwice()
    {
        using var dir = new TempState();
        var env = "TGNET_ROUTING_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, "fixture-callback-bearer");
        try
        {
            var route = Route("local", "codex", new() { ["reply_token_env"] = env });
            var config = Config(dir, route);
            var bot = config.Bots.Single();
            bot.ReplySources.Add(new("fixture_codex", env));
            var codex = new StubAdapter("codex", _ => new RouteResult(new() { ["completed"] = true }, "Сохранённый ответ"));
            var stub = new CallbackFixture();
            using var client = new HttpClient(stub);
            string id;
            using (var first = new GatewayStore(config))
            {
                id = Accept(first, bot);
                using var worker = Worker(config, first, client, codex);
                Assert.True(await worker.DispatchOnceAsync(bot, route, CancellationToken.None));
                Assert.Empty(stub.Calls);
                Assert.Equal("queued", (string?)Assert.Single(first.Status(id)["callbacks"]!.AsArray())!["state"]);
            }
            using var reopened = new GatewayStore(config);
            using var next = Worker(config, reopened, client, codex);
            Assert.True(await next.DispatchOnceAsync(bot, route, CancellationToken.None));
            Assert.False(await next.DispatchOnceAsync(bot, route, CancellationToken.None));
            var request = Assert.Single(stub.Calls);
            Assert.Equal(id, (string?)request["eventId"]);
            Assert.Equal(Assert.Single(codex.Calls).DeliveryId, (string?)request["reply_id"]);
            Assert.Equal("Сохранённый ответ", (string?)request["text"]);
            Assert.Equal("sent", (string?)Assert.Single(reopened.Status(id)["callbacks"]!.AsArray())!["state"]);
        }
        finally { Environment.SetEnvironmentVariable(env, null); }
    }

    [Fact]
    public void EmptyRouteListPersistsEventAndCursor()
    {
        using var dir = new TempState();
        var config = Config(dir);
        var bot = config.Bots.Single();
        using var store = new GatewayStore(config);
        var id = Accept(store, bot);
        Assert.NotNull(store.Event(id));
        Assert.Equal(28, store.GetOffset(bot.Id));
        Assert.Empty(store.Status(id)["deliveries"]!.AsArray());
    }
}
