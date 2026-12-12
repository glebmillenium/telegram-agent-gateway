using System.Text.Json.Nodes;

namespace TelegramGateway.Tests;

public sealed class TelegramReactionRelayTests
{
    private const long Chat = -12345, Topic = 17;
    private const string Route = "wake";

    [Fact]
    public void TheSameReactionSeenByTwoAdministratorsReachesOnlyOriginalRecipientsOnce()
    {
        var (adminA, adminB, alpha, bravo, unrelated) = (Bot("admina"), Bot("adminb"), Bot("alpha"), Bot("bravo"), Bot("unrelated"));
        InStore([adminA, adminB, alpha, bravo, unrelated], store =>
        {
            foreach (var target in new[] { alpha, bravo })
            {
                store.AcceptBatch(target, [Original(target, 81)], 1);
                Assert.NotNull(store.ClaimDelivery(target.Id, Route));
            }

            var first = Normalize(adminA, 100, 81);
            var duplicate = Normalize(adminB, 9138, 81, reordered: true);
            Assert.Single(first.Events);
            Assert.Single(duplicate.Events);
            store.AcceptBatch(adminA, first.Events, first.NextOffset);
            store.AcceptBatch(adminB, duplicate.Events, duplicate.NextOffset);

            string? fingerprint = null;
            foreach (var target in new[] { alpha, bravo })
            {
                var delivered = Assert.IsType<DeliveryJob>(store.ClaimDelivery(target.Id, Route));
                var envelope = delivered.Event.Envelope;
                Assert.Equal("telegram.message.reaction", (string?)envelope["type"]);
                Assert.True(TelegramIngress.CanReply(target, envelope));
                Assert.Equal("telegram", (string?)envelope["data"]!["provenance"]);
                Assert.Equal(Topic, (long?)envelope["data"]!["topic_id"]);
                Assert.Equal(41L, (long?)envelope["data"]!["sender_id"]);
                fingerprint ??= (string?)envelope["data"]!["telegram_reaction_fingerprint"];
                Assert.Equal(fingerprint, (string?)envelope["data"]!["telegram_reaction_fingerprint"]);
                Assert.Null(store.ClaimDelivery(target.Id, Route));
            }

            Assert.Null(store.ClaimDelivery(adminA.Id, Route));
            Assert.Null(store.ClaimDelivery(adminB.Id, Route));
            Assert.Null(store.ClaimDelivery(unrelated.Id, Route));

            // A later change with the same reaction payload is a distinct event.
            var later = Normalize(adminB, 9140, 81, date: 1711111113L);
            store.AcceptBatch(adminB, later.Events, later.NextOffset);
            Assert.NotNull(store.ClaimDelivery(alpha.Id, Route));
            Assert.NotNull(store.ClaimDelivery(bravo.Id, Route));
        });
    }

    [Fact]
    public void AggregateReactionReachesAuthorOfAConfirmedOutgoingReply()
    {
        var (admin, author, unrelated) = (Bot("admina"), Bot("author"), Bot("unrelated"));
        InStore([admin, author, unrelated], store =>
        {
            var original = Original(author, 81);
            var id = (string)original["eventId"]!;
            store.AcceptBatch(author, [original], 1);
            Assert.NotNull(store.ClaimDelivery(author.Id, Route));
            Assert.True(store.ReserveReply(id, "fixture", "reply", "original outgoing"));
            var reply = Assert.IsType<ReplyJob>(store.ClaimReply());
            store.FinishReply(reply, "sent", new JsonObject { ["message_id"] = 82L }, null);

            var counts = Normalize(admin, 100, 82, aggregate: true);
            store.AcceptBatch(admin, counts.Events, counts.NextOffset);
            var delivery = Assert.IsType<DeliveryJob>(store.ClaimDelivery(author.Id, Route));
            Assert.Equal("telegram.message.reaction_count", (string?)delivery.Event.Envelope["type"]);
            Assert.Null(delivery.Event.Envelope["data"]!["sender_id"]);
            Assert.Equal(Topic, (long?)delivery.Event.Envelope["data"]!["topic_id"]);
            Assert.Null(store.ClaimDelivery(admin.Id, Route));
            Assert.Null(store.ClaimDelivery(unrelated.Id, Route));
        });
    }

    [Fact]
    public void UnrelatedAndForeignTopicReactionsNotDeliveredAndBotSetReactionNotNormalized()
    {
        var (admin, author) = (Bot("admina"), Bot("author"));
        InStore([admin, author], store =>
        {
            var unrelated = Normalize(admin, 100, 96);
            store.AcceptBatch(admin, unrelated.Events, unrelated.NextOffset);
            Assert.Null(store.ClaimDelivery(admin.Id, Route));
            Assert.Null(store.ClaimDelivery(author.Id, Route));

            store.AcceptBatch(author, [Original(author, 81)], 1);
            Assert.NotNull(store.ClaimDelivery(author.Id, Route));

            var mismatched = Normalize(admin, 101, 81, topic: 18);
            store.AcceptBatch(admin, mismatched.Events, mismatched.NextOffset);
            Assert.Null(store.ClaimDelivery(author.Id, Route));

            var botSet = Normalize(admin, 102, 81, actorBot: true);
            Assert.Empty(botSet.Events);
            Assert.Null(store.ClaimDelivery(author.Id, Route));
        });
    }

    private static void InStore(BotConfig[] bots, Action<GatewayStore> action)
    {
        var dir = Directory.CreateTempSubdirectory("gateway-admin-reaction-");
        try
        {
            using var store = new GatewayStore(new() { StateDirectory = dir.FullName, Bots = [.. bots] });
            action(store);
        }
        finally { dir.Delete(true); }
    }

    private static BotConfig Bot(string id) => new()
    {
        Id = id, TokenEnv = "FIXTURE_" + id,
        Options = new JsonObject
        {
            ["username"] = id + "_bot",
            ["scopes"] = new JsonArray(new JsonObject { ["chat_id"] = Chat })
        },
        Routes = [new RouteConfig { Id = Route, Type = "webhook" }]
    };

    private static JsonObject Original(BotConfig bot, long msg) => new()
    {
        ["eventId"] = $"bot:{bot.Id}_bot:tg-{Chat}-{Topic}-{msg}", ["type"] = "telegram.message.created",
        ["data"] = new JsonObject
        {
            ["chat_id"] = Chat, ["topic_id"] = Topic, ["message_id"] = msg,
            ["sender_id"] = 42L, ["provenance"] = "human", ["text"] = "source text"
        }
    };

    private static TelegramBatch Normalize(BotConfig admin, long update, long msg, long topic = Topic,
        long date = 1711111112L, bool reordered = false, bool aggregate = false, bool actorBot = false)
    {
        var main = new JsonObject
        {
            ["chat"] = new JsonObject { ["id"] = Chat, ["type"] = "supergroup" },
            ["message_id"] = msg, ["date"] = date
        };
        var first = new JsonObject { ["type"] = "emoji", ["emoji"] = "👍" };
        var second = new JsonObject { ["emoji"] = "👀", ["type"] = "emoji" };
        if (aggregate)
            main["reactions"] = new JsonArray(new JsonObject { ["type"] = first, ["total_count"] = 1L });
        else
        {
            main["user"] = new JsonObject { ["id"] = 41L, ["is_bot"] = actorBot };
            main["old_reaction"] = new JsonArray();
            main["new_reaction"] = reordered ? new JsonArray(second, first) : new JsonArray(first, second);
        }
        var updateData = new JsonObject
        {
            ["update_id"] = update,
            [aggregate ? "message_reaction_count" : "message_reaction"] = main
        };
        return TelegramIngress.Normalize(admin, new JsonArray(updateData), 0,
            (_, _, _) => false, (_, _) => (false, null), (_, _) => (true, topic));
    }
}
