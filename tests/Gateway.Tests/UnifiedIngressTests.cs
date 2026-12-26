using System.Text.Json.Nodes;
using TelegramGateway;

namespace Gateway.Tests;

public sealed class UnifiedIngressTests
{
    private static BotConfig Bot() => new()
    {
        Id = "fixture", TokenEnv = "UNUSED",
        Options = JsonNode.Parse("""{"username":"fixture_bot","scopes":[{"chat_id":-123,"topic_id":7}]}""")!.AsObject()
    };

    private static JsonObject Update(long updateId, string kind, JsonObject message) =>
        new() { ["update_id"] = updateId, [kind] = message };

    private static JsonObject Message(string text = "@fixture_bot hello")
    {
        var message = JsonNode.Parse("""
            {"message_id":12,"chat":{"id":-123,"type":"supergroup"},"message_thread_id":7,
             "date":1711111111,"from":{"id":41,"is_bot":false}}
            """)!.AsObject();
        message["text"] = text;
        return message;
    }

    [Theory]
    [InlineData("message", "is_bot")]
    [InlineData("message", "forward_origin")]
    [InlineData("message", "is_automatic_forward")]
    [InlineData("message", "sender_chat")]
    [InlineData("message", "via_bot")]
    [InlineData("business_message", "business_connection_id")]
    [InlineData("guest_message", "guest_query_id")]
    public void DeliversAddressedTelegramMessagesWithoutGrantingOwnerIdentity(string kind, string field)
    {
        var bot = Bot();
        var message = Message();
        if (field == "is_bot")
            message["from"]!["is_bot"] = true;
        else if (field == "sender_chat")
        {
            message["sender_chat"] = new JsonObject { ["id"] = -123L };
            message.Remove("from");
        }
        else
            message[field] = field.EndsWith("_id", StringComparison.Ordinal) ? JsonValue.Create("fixture-id") :
                new JsonObject();
        var result = TelegramIngress.Normalize(bot, new JsonArray(Update(2, kind, message)), 0, (_, _, _) => false);
        var ev = Assert.Single(result.Events);
        Assert.Equal("telegram", (string?)ev["data"]!["provenance"]);
        Assert.Equal("@fixture_bot hello", (string?)ev["data"]!["text"]);
        Assert.True(TelegramIngress.CanReply(bot, ev));
        Assert.Equal(3, result.NextOffset);
    }

    [Fact]
    public void ForumTopicRootDoesNotAddressItsCreator()
    {
        var kira = Bot();
        kira.Options["username"] = "kira_gateway_bot";
        var erica = Bot();
        erica.Options["username"] = "erica_gateway_bot";
        var message = Message("@erica_gateway_bot hello");
        var parent = JsonNode.Parse("""
            {"message_id":7,"from":{"is_bot":true,"username":"kira_gateway_bot"},
             "forum_topic_created":{"name":"ERP"}}
            """)!.AsObject();
        message["reply_to_message"] = parent;
        TelegramBatch Read(BotConfig bot, bool all = false) =>
            TelegramIngress.Normalize(bot, new JsonArray(Update(2, "message", message.DeepClone().AsObject())),
                0, (_, _, _) => false, receiveAll: (_, _) => all);

        Assert.Empty(Read(kira).Events);
        Assert.Single(Read(erica).Events);
        parent.Remove("forum_topic_created");
        message["is_topic_message"] = true;
        Assert.Empty(Read(kira).Events);
        Assert.Single(Read(erica).Events);
        Assert.Single(Read(kira, all: true).Events);
        Assert.Single(Read(erica, all: true).Events);
        message.Remove("is_topic_message");
        message["chat"]!["is_forum"] = true;
        Assert.Empty(Read(kira).Events);
        message["text"] = "@kira_gateway_bot hello";
        Assert.Single(Read(kira).Events);

        message["text"] = "reply without a mention";
        parent["message_id"] = 10;
        Assert.Single(Read(kira).Events);
        Assert.Empty(Read(erica).Events);
    }

    [Fact]
    public void EditsWithoutAMentionAndReactionsReachPriorRecipientInSameTopic()
    {
        var bot = Bot();
        var edit = Message("Edited text no longer has a mention.");
        // Telegram supplies the original message ID for an edit and for all reactions.
        var reaction = JsonNode.Parse("""
             {"chat":{"id":-123,"type":"supergroup"},"message_id":12,"date":1711111112,
              "user":{"id":93,"is_bot":false},
              "old_reaction":[],"new_reaction":[{"type":"emoji","emoji":"👍"}]}
             """)!.AsObject();
        var counts = JsonNode.Parse("""
             {"chat":{"id":-123,"type":"supergroup"},"message_id":12,"date":1711111113,
              "reactions":[{"type":{"type":"emoji","emoji":"👍"},"total_count":2}]}
             """)!.AsObject();
        var result = TelegramIngress.Normalize(bot,
            new JsonArray(Update(2, "message", Message()), Update(3, "edited_message", edit),
                Update(4, "message_reaction", reaction), Update(5, "message_reaction_count", counts)), 0,
            (_, _, _) => false);
        Assert.Equal(new[]
        {
            "telegram.message.created", "telegram.message.edited",
            "telegram.message.reaction", "telegram.message.reaction_count"
        }, result.Events.Select(ev => (string?)ev["type"]));
        Assert.Equal(4, result.Events.Select(ev => (string?)ev["eventId"]).Distinct().Count());
        Assert.All(result.Events, ev =>
        {
            Assert.True(TelegramIngress.CanReply(bot, ev));
            Assert.Equal(7L, (long?)ev["data"]!["topic_id"]);
            Assert.Equal(12L, (long?)ev["data"]!["message_id"]);
        });
        Assert.Equal("telegram", (string?)result.Events[1]["data"]!["provenance"]);
        Assert.Equal("👍", (string?)Assert.Single(result.Events[2]["data"]!["new_reaction"]!.AsArray())!["emoji"]);
        Assert.Null(result.Events[3]["data"]!["sender_id"]);
    }

    [Fact]
    public void OutOfScopeMessagesAndUnroutableReactionsRemainExcluded()
    {
        var bot = Bot();
        var message = Message();
        message["chat"]!["id"] = -987L;
        var reaction = JsonNode.Parse("""{"chat":{"id":-123,"type":"supergroup"},"message_id":23}""")!.AsObject();
        var batch = TelegramIngress.Normalize(bot,
            new JsonArray(Update(2, "message", message), Update(3, "message_reaction", reaction)), 0,
            (_, _, _) => false, (_, _) => (true, 8L));
        Assert.Empty(batch.Events);
    }

    [Fact]
    public void SenderIdDoesNotRestrictScope()
    {
        var bot = Bot();
        var message = Message();
        message["from"]!["id"] = 9341L;
        var ev = Assert.Single(TelegramIngress.Normalize(bot, new JsonArray(Update(2, "message", message)), 0, (_, _, _) => false).Events);
        Assert.Equal(9341L, (long?)ev["data"]!["sender_id"]);
        Assert.True(TelegramIngress.CanReply(bot, ev));
    }
}
