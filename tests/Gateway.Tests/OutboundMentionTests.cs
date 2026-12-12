using System.Text.Json.Nodes;

namespace TelegramGateway.Tests;

public sealed class OutboundMentionTests
{
    private static BotConfig Bot(string id, long telegramId, long chat, params RouteConfig[] routes) => new()
    {
        Id = id, TokenEnv = "FIXTURE_" + id,
        Options = new JsonObject
        {
            ["username"] = id + "_gateway_bot",
            ["expected_bot_id"] = telegramId,
            ["scopes"] = new JsonArray(new JsonObject { ["chat_id"] = chat })
        },
        Routes = [.. routes]
    };

    [Theory]
    [InlineData("sent", "human", true)]
    [InlineData("unknown", "human", false)]
    [InlineData("sent", "gateway_bot", true)]
    public void ConfirmedHumanReplyRoutesMentionsExactlyOnce(string state, string provenance, bool expected)
    {
        const long chat = -12345, topic = 159, original = 815, result = 816;
        const string slack = "slack_route";
        var sofi = Bot("sofi", 51, chat);
        var kira = Bot("kira", 52, chat, new RouteConfig { Id = slack, Type = "slack" });
        var outside = Bot("outside", 53, -9876, new RouteConfig { Id = slack, Type = "slack" });
        var dir = Directory.CreateTempSubdirectory("gateway-outbound-mention-");
        try
        {
            using var store = new GatewayStore(new GatewayConfig { StateDirectory = dir.FullName, Bots = [sofi, kira, outside] });
            var id = $"bot:sofi_gateway_bot:tg-{chat}-{topic}-{original}";
            store.AcceptBatch(sofi, [new JsonObject
            {
                ["eventId"] = id, ["type"] = "telegram.message.created",
                ["data"] = new JsonObject { ["chat_id"] = chat, ["topic_id"] = topic, ["message_id"] = original,
                    ["provenance"] = provenance, ["sender_id"] = 42L }
            }], 1);
            store.AcceptBatch(kira, [], 450);
            Assert.True(store.ReserveReply(id, "source", "key", "Note: @KIRA_gateway_bot and @kira_gateway_bot; @outside_gateway_bot"));
            var job = store.ClaimReply(id, "source", "key")!;
            var receipt = state == "sent" ? new JsonObject { ["message_id"] = result } : null;
            store.FinishReply(job, state, receipt, null);
            store.FinishReply(job, state, receipt, null);
            var expectedId = $"bot:kira_gateway_bot:tg-{chat}-{topic}-{result}";
            if (expected)
            {
                var delivery = Assert.IsType<DeliveryJob>(store.ClaimDelivery(kira.Id, slack));
                Assert.Equal(expectedId, delivery.EventId);
                var data = delivery.Event.Envelope["data"]!;
                Assert.Equal("gateway_bot", (string?)data["provenance"]);
                Assert.Equal("sofi", (string?)data["agent_sender"]);
                Assert.Equal("kira", (string?)data["agent_recipient"]);
                Assert.Equal(51L, (long)data["sender_id"]!);
                Assert.Equal(original, (long)data["reply_to_message_id"]!);
                Assert.Equal(topic, (long)data["topic_id"]!);
                Assert.True(TelegramIngress.CanReply(kira, delivery.Event.Envelope));
            }
            else Assert.Null(store.Event(expectedId));
            Assert.Null(store.ClaimDelivery(kira.Id, slack));
            Assert.Null(store.ClaimDelivery(outside.Id, slack));
            Assert.Equal(450L, store.GetOffset(kira.Id));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("sent", true, false, true)]
    [InlineData("sent", true, true, true)]
    [InlineData("unknown", true, false, false)]
    [InlineData("sent", false, false, false)]
    public void DirectAgentReplyNotifiesOnlyItsInitiator(string state, bool validInitiator, bool explicitMention, bool expected)
    {
        const long chat = -12345, topic = 159, original = 851, result = 852;
        const string slack = "slack_route";
        var sofi = Bot("sofi", 51, chat);
        var kira = Bot("kira", 52, chat, new RouteConfig { Id = slack, Type = "slack" });
        var other = Bot("other", 53, chat, new RouteConfig { Id = slack, Type = "slack" });
        var dir = Directory.CreateTempSubdirectory("gateway-agent-result-");
        try
        {
            using var store = new GatewayStore(new GatewayConfig { StateDirectory = dir.FullName, Bots = [sofi, kira, other] });
            var requestId = $"bot:sofi_gateway_bot:tg-{chat}-{topic}-{original}";
            store.AcceptBatch(sofi, [new JsonObject
            {
                ["eventId"] = requestId, ["type"] = "telegram.message.created",
                ["data"] = new JsonObject
                {
                    ["chat_id"] = chat, ["topic_id"] = topic, ["message_id"] = original,
                    ["provenance"] = "gateway_bot", ["agent_message_kind"] = "request",
                    ["agent_sender"] = "kira", ["agent_recipient"] = "sofi",
                    ["sender_id"] = validInitiator ? 52L : 99L
                }
            }], 1);
            var text = explicitMention ? "@kira_gateway_bot @other_gateway_bot Done" : "Done";
            Assert.True(store.ReserveReply(requestId, "source", "agent_result", text));
            var job = store.ClaimReply(requestId, "source", "agent_result")!;
            var receipt = state == "sent" ? new JsonObject { ["message_id"] = result } : null;
            store.FinishReply(job, state, receipt, null);
            store.FinishReply(job, state, receipt, null);

            var resultId = $"bot:kira_gateway_bot:tg-{chat}-{topic}-{result}";
            if (expected)
            {
                var delivery = Assert.IsType<DeliveryJob>(store.ClaimDelivery(kira.Id, slack));
                Assert.Equal(resultId, delivery.EventId);
                var data = delivery.Event.Envelope["data"]!;
                Assert.Equal("result", (string?)data["agent_message_kind"]);
                Assert.Equal(requestId, (string?)data["request_event_id"]);
                Assert.Equal(original, (long)data["reply_to_message_id"]!);
                Assert.Equal(text, (string?)data["text"]);
            }
            else Assert.Null(store.Event(resultId));
            Assert.Null(store.ClaimDelivery(kira.Id, slack));
            if (expected && explicitMention)
            {
                var otherNotice = Assert.IsType<DeliveryJob>(store.ClaimDelivery(other.Id, slack));
                Assert.Equal("other", (string?)otherNotice.Event.Envelope["data"]!["agent_recipient"]);
                Assert.Null(store.ClaimDelivery(other.Id, slack));
            }
            else Assert.Null(store.ClaimDelivery(other.Id, slack));
        }
        finally { dir.Delete(true); }
    }
}
