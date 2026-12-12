using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramGateway;

namespace Gateway.Tests;

public sealed class DeliveryReactionTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("gateway-reaction-");
        public readonly GatewayConfig Config;
        public Fixture(bool twoBots = false)
        {
            var stem = "TGRX_" + Guid.NewGuid().ToString("N");
            Config = new() { StateDirectory = dir.FullName, Bots = [Bot("alpha", 555, stem + "_A")] };
            if (twoBots) Config.Bots.Add(Bot("beta", 556, stem + "_B"));
        }
        private static BotConfig Bot(string id, long telegramId, string tokenEnv)
        {
            Environment.SetEnvironmentVariable(tokenEnv, telegramId + ":TEST");
            return new()
            {
                Id = id, TokenEnv = tokenEnv,
                Options = new JsonObject
                {
                    ["username"] = id + "_bot", ["expected_bot_id"] = telegramId,
                    ["scopes"] = new JsonArray(new JsonObject { ["chat_id"] = -123L, ["topic_id"] = 7L })
                },
                Routes =
                [
                    new RouteConfig { Id = "route_first", Type = "slack" },
                    new RouteConfig { Id = "route_second", Type = "slack" }
                ]
            };
        }
        public void Dispose()
        {
            foreach (var b in Config.Bots) Environment.SetEnvironmentVariable(b.TokenEnv, null);
            dir.Delete(true);
        }
    }

    private sealed class FakeTelegram(string? failure = null) : HttpMessageHandler
    {
        public readonly List<(long BotId, JsonObject Body)> Marks = [];
        public int Messages { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var endpoint = req.RequestUri!;
            long botId = endpoint.AbsolutePath.Contains("556:TEST", StringComparison.Ordinal) ? 556L : 555L;
            var method = endpoint.Segments.Last();
            var body = (await req.Content!.ReadFromJsonAsync<JsonObject>(ct))!;
            JsonNode? result;
            switch (method)
            {
                case "getMe":
                    result = new JsonObject { ["id"] = botId, ["username"] = botId == 555 ? "alpha_bot" : "beta_bot", ["is_bot"] = true };
                    break;
                case "getWebhookInfo": result = new JsonObject { ["url"] = "" }; break;
                case "getChat": result = new JsonObject { ["id"] = -123L, ["type"] = "supergroup" }; break;
                case "getChatMember": result = new JsonObject
                    { ["user"] = new JsonObject { ["id"] = botId }, ["status"] = "member" }; break;
                case "setMessageReaction":
                    Marks.Add((botId, body));
                    if (failure == "network") throw new HttpRequestException("delivered but confirmation lost");
                    if (failure == "rejected") return Packet(JsonNode.Parse("""
                        {"ok":false,"error_code":400,"description":"REACTION_INVALID"}
                        """)!, HttpStatusCode.BadRequest);
                    result = JsonValue.Create(true);
                    break;
                case "sendMessage": Messages++; throw new InvalidOperationException("Receipt must not send a message.");
                default: throw new InvalidOperationException("Unexpected fake method.");
            }
            return Packet(new JsonObject { ["ok"] = true, ["result"] = result }, HttpStatusCode.OK);
        }

        private static HttpResponseMessage Packet(JsonNode content, HttpStatusCode status) =>
            new(status) { Content = JsonContent.Create(content) };
    }

    private static string Enqueue(GatewayStore store, BotConfig bot, long mid, long upd)
    {
        var message = new JsonObject
        {
            ["message_id"] = mid, ["chat"] = new JsonObject { ["id"] = -123L, ["type"] = "supergroup" },
            ["message_thread_id"] = 7L, ["date"] = 1711111111L,
            ["from"] = new JsonObject { ["id"] = 41L, ["is_bot"] = false }, ["text"] = "@alpha_bot @beta_bot Message"
        };
        var update = new JsonObject { ["update_id"] = upd, ["message"] = message };
        var batch = TelegramIngress.Normalize(bot, new JsonArray(update), 0, (_, _, _) => false);
        store.AcceptBatch(bot, batch.Events, batch.NextOffset);
        return (string)Assert.Single(batch.Events)["eventId"]!;
    }

    private static DeliveryReactionWorker Worker(GatewayConfig config, GatewayStore store, HttpClient http) =>
        new(config, store, new TelegramTransport(http), NullLogger<DeliveryReactionWorker>.Instance, new GatewayListener());

    private static void Finish(GatewayStore store, BotConfig bot, int route, string state)
    {
        var id = bot.Routes[route].Id;
        var job = Assert.IsType<DeliveryJob>(store.ClaimDelivery(bot.Id, id));
        store.FinishDelivery(job.EventId, id, state, state == "delivered" ? new JsonObject { ["accepted"] = true } : null,
            state == "delivered" ? null : "fixture");
    }

    [Fact]
    public async Task MarksOneMessageOnceFromEachBotOnlyAfterConfirmedDelivery()
    {
        using var fixture = new Fixture(twoBots: true);
        using var store = new GatewayStore(fixture.Config);
        using var fake = new FakeTelegram();
        using var client = new HttpClient(fake);
        using var worker = Worker(fixture.Config, store, client);
        var alpha = fixture.Config.Bots[0];
        var beta = fixture.Config.Bots[1];
        var alphaEvent = Enqueue(store, alpha, 23L, 10L);
        var betaEvent = Enqueue(store, beta, 23L, 20L);
        Assert.False(await worker.DispatchOnceAsync(CancellationToken.None));
        Assert.Empty(fake.Marks);

        Finish(store, alpha, 0, "delivered");
        Finish(store, alpha, 1, "delivered");
        Finish(store, beta, 0, "rejected");
        Assert.True(await worker.DispatchOnceAsync(CancellationToken.None));
        Assert.False(await worker.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(555L, Assert.Single(fake.Marks).BotId);
        Assert.Equal("applied", (string?)store.Status(alphaEvent)["delivery_reaction"]?["state"]);
        Assert.Null(store.Status(betaEvent)["delivery_reaction"]);

        Finish(store, beta, 1, "delivered");
        Assert.True(await worker.DispatchOnceAsync(CancellationToken.None));
        Assert.False(await worker.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(new[] { 555L, 556L }, fake.Marks.Select(entry => entry.BotId));
        Assert.All(fake.Marks, entry =>
        {
            Assert.Equal(23L, (long?)entry.Body["message_id"]);
            Assert.Equal(-123L, (long?)entry.Body["chat_id"]);
            Assert.Equal("👀", (string?)Assert.Single(entry.Body["reaction"]!.AsArray())!["emoji"]);
        });
        Assert.Equal(0, fake.Messages);
    }

    [Theory]
    [InlineData("network", "unknown")]
    [InlineData("rejected", "failed")]
    public async Task OptionalMarkerFailureDoesNotReplayOrBlockMainDelivery(string failure, string markerState)
    {
        using var fixture = new Fixture();
        var bot = Assert.Single(fixture.Config.Bots);
        using var fake = new FakeTelegram(failure);
        using var client = new HttpClient(fake);
        string first;
        using (var store = new GatewayStore(fixture.Config))
        {
            using var worker = Worker(fixture.Config, store, client);
            first = Enqueue(store, bot, 23L, 10L);
            Finish(store, bot, 0, "delivered");
            Assert.True(await worker.DispatchOnceAsync(CancellationToken.None));
            Assert.Equal(markerState, (string?)store.Status(first)["delivery_reaction"]?["state"]);
            Assert.Equal("delivered", (string?)store.Status(first)["deliveries"]![0]!["state"]);
        }
        using (var reopened = new GatewayStore(fixture.Config))
        {
            using var worker = Worker(fixture.Config, reopened, client);
            Assert.False(await worker.DispatchOnceAsync(CancellationToken.None));
            Assert.Single(fake.Marks);

            var second = Enqueue(reopened, bot, 24L, 11L);
            Finish(reopened, bot, 0, "delivered");
            Assert.True(await worker.DispatchOnceAsync(CancellationToken.None));
            Assert.Equal("delivered", (string?)reopened.Status(second)["deliveries"]![0]!["state"]);
            Assert.Equal(2, fake.Marks.Count);
            Assert.Equal(0, fake.Messages);
        }
    }
}
