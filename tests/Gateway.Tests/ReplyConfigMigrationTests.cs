using System.Text.Json.Nodes;

namespace TelegramGateway.Tests;

public sealed class ReplyConfigMigrationTests
{
    [Fact]
    public async Task MigrationPreservesAnExistingEventReplyAndCursor()
    {
        var temp = Directory.CreateTempSubdirectory("gateway-migrate-reply-");
        try
        {
            var oldPath = Path.Combine(temp.FullName, "old.json");
            var newPath = Path.Combine(temp.FullName, "new.json");
            File.WriteAllText(oldPath, """
                {"stateDirectory":"state","bots":[{"id":"fixture","tokenEnv":"FIXTURE_BOT",
                "options":{"username":"fixture_bot","scopes":[{"chat_id":-12345,"all_topics":true}]},
                "replySources":[{"id":"legacy_source","tokenEnv":"LEGACY_REPLY"}]}]}
                """);
            File.WriteAllText(newPath, """
                {"stateDirectory":"state","bots":[{"id":"fixture","tokenEnv":"FIXTURE_BOT",
                "username":"fixture_bot","scopes":[{"chat_id":-12345}]}]}
                """);
            var before = GatewayConfig.Load(oldPath);
            var after = GatewayConfig.Load(newPath);
            var ob = before.Bots.Single();
            var nb = after.Bots.Single(); Assert.True(TelegramIngress.CanReply(nb, JsonNode.Parse("""{"eventId":"bot:fixture_bot:tg--12345-999-81","type":"telegram.message.created","data":{"chat_id":-12345,"topic_id":999,"message_id":81,"sender_id":41,"provenance":"human"}}""")!.AsObject()));
            const string id = "bot:fixture_bot:tg--12345-17-81";
            using (var store = new GatewayStore(before))
            {
                var e = JsonNode.Parse("""
                    {"eventId":"bot:fixture_bot:tg--12345-17-81","type":"telegram.message.created",
                    "data":{"chat_id":-12345,"topic_id":17,"message_id":81,"sender_id":41,"provenance":"human"}}
                    """)!.AsObject();
                store.AcceptBatch(ob,[e],101);
                Assert.True(store.ReserveReply(id,"legacy_source","result","done"));
                var job = store.ClaimReply(id,"legacy_source","result")!;
                store.FinishReply(job,"sent",new JsonObject{["message_id"]=7001L},null);
            }
            Assert.Equal(0, await Program.Main(["--migrate-reply-config", oldPath, newPath]));
            using var migrated = new GatewayStore(after);
            Assert.Equal(101,migrated.GetOffset(nb.Id));
            Assert.Equal(nb.Fingerprint(),migrated.Event(id)!.Fingerprint);
            Assert.False(migrated.ReserveReply(id,"fixture_reply","result","done",singleReply:true));
            Assert.Equal(7001,(long)migrated.ReplyResult(id,"fixture_reply","result",true)["receipt"]!["message_id"]!);
        }
        finally { temp.Delete(true); }
    }
}
