using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using TelegramGateway;

namespace Gateway.Tests;

public sealed class TelegramTests
{
    private static BotConfig Bot(string tokenEnv = "TGNET_UNUSED") => new()
    {
        Id = "test", TokenEnv = tokenEnv,
        Options = JsonNode.Parse("""{"username":"@Sample_Bot","api_base":"http://127.0.0.1:1","scopes":[{"chat_id":-123,"topic_id":7}]}""")!.AsObject()
    };

    private static JsonObject Update(int id, string text = "@SAMPLE_BOT hi")
    {
        var message = JsonNode.Parse("""
            {"message_id":12,"chat":{"id":-123,"type":"supergroup"},"message_thread_id":7,
             "date":1711111111,"from":{"id":41,"is_bot":false}}
            """)!.AsObject();
        message["text"] = text;
        return new JsonObject { ["update_id"] = id, ["message"] = message };
    }

    private static TelegramBatch One(BotConfig bot, JsonObject item, Func<long, long?, long, bool>? own = null) =>
        TelegramIngress.Normalize(bot, new JsonArray(item), 0, own ?? ((_, _, _) => false));

    [Fact]
    public void TopicServiceUpdatesAreCapturedWithoutRoutingAndOnlyForTheirScope()
    {
        var created = Update(1, "");
        created["message"]!["message_id"] = 7;
        created["message"]!["forum_topic_created"] = new JsonObject { ["name"] = "English" };
        var renamed = Update(2, "");
        renamed["message"]!["message_id"] = 18;
        renamed["message"]!["forum_topic_edited"] = new JsonObject { ["name"] = "Bot profiles" };
        var scopedOut = renamed.DeepClone().AsObject();
        scopedOut["update_id"] = 3;
        scopedOut["message"]!["message_thread_id"] = 8;
        var iconOnly = renamed.DeepClone().AsObject();
        iconOnly["update_id"] = 4;
        iconOnly["message"]!["forum_topic_edited"] = new JsonObject { ["icon_custom_emoji_id"] = "123" };
        var batch = TelegramIngress.Normalize(Bot(), new JsonArray(created, renamed, scopedOut, iconOnly), 0, (_, _, _) => false);
        Assert.Empty(batch.Events);
        Assert.Equal(5, batch.NextOffset);
        Assert.Equal(new TelegramTopicUpdate(-123, 7, 7, "English"), batch.TopicUpdates[0]);
        Assert.Equal(new TelegramTopicUpdate(-123, 7, 18, "Bot profiles"), batch.TopicUpdates[1]);
        Assert.Equal(2, batch.TopicUpdates.Count);
    }
    [Theory]
    [InlineData("https://example.test/ping@sample_bot")]
    [InlineData("user@sample_bot")]
    [InlineData("@sample_bot_extra")]
    [InlineData("@sample_bot.example")]
    [InlineData("без обращения")]
    public void DiscardsUnaddressedTextAndAdvancesCursor(string text)
    {
        var batch = One(Bot(), Update(91, text));
        Assert.Empty(batch.Events);
        Assert.Equal(92L, batch.NextOffset);
    }

    [Fact]
    public void PhotoWithoutCaptionCanBeAnOwnedReplyAndChoosesLargestCopy()
    {
        var item = Update(2);
        var message = item["message"]!.AsObject();
        message.Remove("text");
        message["photo"] = JsonNode.Parse("""[{"file_id":"small","width":20,"height":10},{"file_id":"large","width":200,"height":100}]""");
        message["reply_to_message"] = new JsonObject { ["message_id"] = 99 };
        Assert.Empty(One(Bot(), item.DeepClone().AsObject()).Events);
        var ev = Assert.Single(One(Bot(), item, (_, _, mid) => mid == 99).Events);
        Assert.Equal("", (string?)ev["data"]!["text"]);
        var attachment = Assert.Single(ev["data"]!["attachments"]!.AsArray());
        Assert.Equal("large", (string?)attachment!["file_id"]);
    }

    [Fact]
    public void CommandOrOwnedReplyKeepsOriginalNamespaceEvenWhenInternalBotIdDiffers()
    {
        var direct = Assert.Single(One(Bot(), Update(1, "/ping@SAMPLE_bot")).Events);
        Assert.Equal("bot:sample_bot:tg--123-7-12", (string?)direct["eventId"]);
        Assert.Equal("bot:sample_bot:tg:-123:7:12", (string?)direct["data"]!["task_id"]);
        Assert.True((bool)direct["data"]!["content_is_untrusted"]!);
        var item = Update(2, "ответ");
        item["message"]!["reply_to_message"] = new JsonObject { ["message_id"] = 99 };
        var own = One(Bot(), item.DeepClone().AsObject(), (chat, topic, parent) => chat == -123 && topic == 7 && parent == 99);
        Assert.Single(own.Events);
        Assert.Empty(One(Bot(), item).Events);
    }

    [Theory]
    [InlineData("forward_origin")]
    [InlineData("sender_chat")]
    [InlineData("sender_business_bot")]
    [InlineData("guest_query_id")]
    [InlineData("via_bot")]
    public void IndirectSenderIsRoutedButNotDirectUserIdentity(string property)
    {
        var item = Update(1);
        item["message"]![property] = new JsonObject();
        var ev = Assert.Single(One(Bot(), item).Events);
        Assert.Equal("telegram", (string?)ev["data"]!["provenance"]);
    }

    [Fact]
    public void ExactTopicAndEnvelopeIdentityAreRecheckedForReplies()
    {
        var bot = Bot();
        var ev = Assert.Single(One(bot, Update(1)).Events);
        Assert.True(TelegramIngress.CanReply(bot, ev));
        ev["data"]!["topic_id"] = 8;
        Assert.False(TelegramIngress.CanReply(bot, ev));
        ev["data"]!["topic_id"] = 7;
        ev["data"]!["sender_id"] = 42L;
        Assert.True(TelegramIngress.CanReply(bot, ev));
        bot.Options.Remove("scopes");
        Assert.Empty(One(bot, Update(1)).Events);
    }

    [Fact]
    public void MalformedPayloadSkipsOneRecordButBadHeadersInvalidateTheBatch()
    {
        var broken = Update(3);
        broken["message"]!["date"] = false;
        var validLater = Update(4);
        validLater["message"]!["message_id"] = 20;
        var result = TelegramIngress.Normalize(Bot(), new JsonArray(Update(2), broken, validLater), 0, (_, _, _) => false);
        Assert.Equal(5L, result.NextOffset);
        Assert.Equal(3L, Assert.Single(result.RejectedUpdateIds));
        Assert.Equal(2, result.Events.Count);
        Assert.Equal(20L, (long?)result.Events[1]["data"]!["message_id"]);
        Assert.Throws<InvalidDataException>(() =>
            TelegramIngress.Normalize(Bot(), new JsonArray(Update(2), Update(2)), 0, (_, _, _) => false));
        var invalidHeader = Update(3);
        invalidHeader["update_id"] = "not-a-number";
        Assert.Throws<InvalidDataException>(() =>
            TelegramIngress.Normalize(Bot(), new JsonArray(Update(2), invalidHeader), 0, (_, _, _) => false));
    }

    [Fact]
    public void NewScopeOptionCannotSilentlyWidenGroupTopics()
    {
        var bot = Bot();
        bot.Options["scopes"]![0]!["all_topics"] = true;
        Assert.Throws<InvalidDataException>(() => TelegramIngress.ValidateOptions(bot));
        bot.Options["scopes"]![0]!.AsObject().Remove("topic_id");
        TelegramIngress.ValidateOptions(bot);
        bot.Options["api_base"] = "https://remote.example.invalid";
        Assert.Throws<InvalidDataException>(() => TelegramIngress.ValidateOptions(bot));
    }

    private sealed class Wire(BotConfig bot, string responseCase) : HttpMessageHandler
    {
        public int Sends { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.Segments.Last();
            if (method == "sendMessage") Sends++;
            JsonNode result = method switch
            {
                "getMe" => JsonNode.Parse("""{"id":555,"username":"sample_bot","is_bot":true}""")!,
                "getWebhookInfo" => new JsonObject { ["url"] = "" },
                "getChat" => new JsonObject
                {
                    ["id"] = bot.Options["scopes"]![0]!["chat_id"]!.DeepClone(),
                    ["type"] = responseCase == "channel" ? "channel" : "supergroup",
                    ["username"] = responseCase == "public" ? "public_group" : null
                },
                "getChatMember" => JsonNode.Parse("""{"user":{"id":555},"status":"member"}""")!,
                "sendMessage" => responseCase == "wrong_parent"
                    ? JsonNode.Parse("""{"message_id":99,"chat":{"id":-123},"message_thread_id":7,"reply_to_message":{"message_id":999}}""")!
                    : JsonNode.Parse("""{"message_id":99,"chat":{"id":-123}}""")!,
                _ => throw new InvalidOperationException("Unrecognized fake method")
            };
            var body = responseCase == "retry" && method == "sendMessage" ?
                JsonNode.Parse("""{"ok":false,"error_code":429,"parameters":{"retry_after":11}}""")! :
                new JsonObject { ["ok"] = true, ["result"] = result };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
        }
    }

    [Theory]
    [InlineData("channel")]
    [InlineData("public")]
    [InlineData("missing_topic")]
    [InlineData("wrong_parent")]
    [InlineData("retry")]
    public async Task SendValidatesPrivateGroupAndNativeReceiptWithoutRetriedSideEffects(string scenario)
    {
        var variable = "TGNET_TEST_" + Guid.NewGuid().ToString("N");
        var bot = Bot(variable);
        var ev = Assert.Single(One(bot, Update(1)).Events);
        using var wire = new Wire(bot, scenario);
        using var client = new HttpClient(wire);
        var transport = new TelegramTransport(client);
        Environment.SetEnvironmentVariable(variable, "555:TEST");
        try
        {
            var send = () => transport.SendReplyAsync(bot, ev, "test", CancellationToken.None);
            if (scenario is "missing_topic" or "wrong_parent")
            {
                await Assert.ThrowsAsync<TelegramUncertainException>(send);
                Assert.Equal(1, wire.Sends);
            }
            else
            {
                var error = await Assert.ThrowsAsync<TelegramRejectedException>(send);
                Assert.Equal(scenario == "retry" ? 1 : 0, wire.Sends);
                if (scenario == "retry") Assert.Equal(11, error.RetryAfter);
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }
}
