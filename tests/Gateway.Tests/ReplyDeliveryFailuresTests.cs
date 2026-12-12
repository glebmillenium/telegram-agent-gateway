using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;

namespace TelegramGateway.Tests;

public sealed class ReplyDeliveryFailuresTests
{
    [Theory]
    [InlineData("missing_parent", "failed", "telegram_reply_parent_missing", 2)]
    [InlineData("lost_receipt", "unknown", "telegram_unconfirmed", 2)]
    [InlineData("preflight_unavailable", "queued", "telegram_preflight_unavailable", 1)]
    public async Task EarlierFailureNeverBlocksFollowingReply(string failure, string expectedState, string expectedError, int expectedPosts)
    {
        const long chat = -12345, topic = 17;
        const string firstId = "bot:fixture_bot:tg--12345-17-81", secondId = "bot:fixture_bot:tg--12345-17-82";
        const string source = "fixture_reply";
        var tokenName = "GATEWAY_REPLY_FAILURE_" + Guid.NewGuid().ToString("N");
        var dir = Directory.CreateTempSubdirectory("gateway-reply-failure-");
        Environment.SetEnvironmentVariable(tokenName, "555:TEST");
        try
        {
            var bot = new BotConfig
            {
                Id = "fixture", TokenEnv = tokenName,
                ReplySources = [new(source, tokenName + "_REPLY")],
                Options = JsonNode.Parse("""{"username":"fixture_bot","expected_bot_id":555,"scopes":[{"chat_id":-12345,"topic_id":17}]}""")!.AsObject()
            };
            var config = new GatewayConfig { StateDirectory = dir.FullName, Bots = [bot] };
            using var store = new GatewayStore(config);
            var fixture = new Fixture(failure);
            using var http = new HttpClient(fixture);
            var service = new ReplyService(config, store, new TelegramTransport(http), NullLogger<ReplyService>.Instance);

            JsonObject Inbound(string eventId, long id) => new()
            {
                ["eventId"] = eventId, ["type"] = "telegram.message.created", ["data"] = new JsonObject
                {
                    ["chat_id"] = chat, ["topic_id"] = topic, ["message_id"] = id, ["sender_id"] = 41L,
                    ["provenance"] = "telegram", ["text"] = "source text"
                }
            };
            store.AcceptBatch(bot, [Inbound(firstId, 81), Inbound(secondId, 82)], 1);
            Assert.True(store.ReserveReply(firstId, source, "first", "failed or unconfirmed reply"));
            Assert.True(store.ReserveReply(secondId, source, "second", "next reply"));
            var first = store.ClaimReply();
            Assert.NotNull(first);
            Assert.Equal(firstId, first.EventId);
            await service.SendAsync(first, CancellationToken.None);

            var failed = store.ReplyResult(firstId, source, "first", false);
            Assert.Equal(expectedState, (string?)failed["status"]);
            Assert.Equal(expectedError, (string?)failed["error"]);
            Assert.Null(failed["receipt"]);
            Assert.False(store.ReserveReply(firstId, source, "first", "failed or unconfirmed reply"));

            var second = store.ClaimReply();
            Assert.NotNull(second);
            Assert.Equal(secondId, second.EventId);
            await service.SendAsync(second, CancellationToken.None);
            Assert.Equal("sent", (string?)store.ReplyResult(secondId, source, "second", false)["status"]);
            Assert.Equal(expectedPosts, fixture.Posts);
        }
        finally
        {
            Environment.SetEnvironmentVariable(tokenName, null);
            dir.Delete(true);
        }
    }

    private sealed class Fixture(string failure) : HttpMessageHandler
    {
        private bool preflightFailed;
        public int Posts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.Segments.Last();
            var payload = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
            if (method == "getMe" && failure == "preflight_unavailable" && !preflightFailed)
            {
                preflightFailed = true;
                throw new HttpRequestException("Temporary failure before the reply post.");
            }
            if (method == "sendMessage")
            {
                Posts++;
                var parent = (long)payload!["reply_parameters"]!["message_id"]!;
                Assert.False((bool)payload["reply_parameters"]!["allow_sending_without_reply"]!);
                if (parent == 81 && failure == "lost_receipt") throw new HttpRequestException("Receipt was not returned.");
                if (parent == 81 && failure == "missing_parent")
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = JsonContent.Create(new { ok = false, error_code = 400, description = "Bad Request: message to be replied not found" })
                    };
                return Success(new { chat = new { id = -12345 }, message_thread_id = 17, message_id = 1001, reply_to_message = new { message_id = parent } });
            }
            return method switch
            {
                "getMe" => Success(new { id = 555, is_bot = true, username = "fixture_bot" }),
                "getWebhookInfo" => Success(new { url = "" }),
                "getChat" => Success(new { id = -12345, type = "supergroup" }),
                "getChatMember" => Success(new { user = new { id = 555 }, status = "member" }),
                _ => throw new InvalidOperationException("Unexpected mock Telegram method.")
            };
        }

        private static HttpResponseMessage Success(object result) => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true, result }) };
    }
}
