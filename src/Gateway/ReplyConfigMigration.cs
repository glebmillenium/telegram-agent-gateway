using Microsoft.Data.Sqlite;

namespace TelegramGateway;

internal static class ReplyConfigMigration
{
    internal static int Run(GatewayConfig before, GatewayConfig after)
    {
        if (!string.Equals(before.StateDirectory, after.StateDirectory, StringComparison.OrdinalIgnoreCase) ||
            before.Port != after.Port || before.AgentChat != after.AgentChat || before.AgentTopic != after.AgentTopic ||
            !before.Bots.Select(b => b.Id).SequenceEqual(after.Bots.Select(b => b.Id)))
            throw new InvalidDataException("This operation may change reply configuration only.");
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(before.StateDirectory, "gateway-dotnet.sqlite"),
            Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        conn.Open();
        using var tx = conn.BeginTransaction();
        int updated = 0;
        foreach (var oldBot in before.Bots)
        {
            var newBot = after.Bots.Single(b => b.Id == oldBot.Id);
            var prior = oldBot.EffectiveReplySources.Single();
            var next = newBot.EffectiveReplySources.Single();
            if (oldBot.TokenEnv != newBot.TokenEnv) throw new InvalidDataException("migration_token");
            if (prior.StandingChat != next.StandingChat || prior.StandingTopic != next.StandingTopic)
                throw new InvalidDataException("migration_standing_destination");
            var oldOptions = oldBot.Options.DeepClone().AsObject();
            if (oldOptions["scopes"] is System.Text.Json.Nodes.JsonArray scopes)
                foreach (var scope in scopes.OfType<System.Text.Json.Nodes.JsonObject>())
                    if ((bool?)scope["all_topics"] == true && !scope.ContainsKey("topic_id")) scope.Remove("all_topics");
            if (!System.Text.Json.Nodes.JsonNode.DeepEquals(oldBot.Options, newBot.Options) &&
                !System.Text.Json.Nodes.JsonNode.DeepEquals(oldOptions, newBot.Options))
            {
                var newOptions = newBot.Options.DeepClone().AsObject();
                if (newOptions["scopes"] is System.Text.Json.Nodes.JsonArray newScopes)
                    foreach (var scope in newScopes.OfType<System.Text.Json.Nodes.JsonObject>())
                        if ((bool?)scope["all_topics"] == true && !scope.ContainsKey("topic_id")) scope.Remove("all_topics");
                if (!System.Text.Json.Nodes.JsonNode.DeepEquals(oldOptions, newOptions))
                    throw new InvalidDataException("migration_incoming_policy");
            }
            if (System.Text.Json.JsonSerializer.Serialize(oldBot.Routes) != System.Text.Json.JsonSerializer.Serialize(newBot.Routes))
                throw new InvalidDataException("migration_routes");
            var oldHash = oldBot.Fingerprint();
            var newHash = newBot.Fingerprint();
            if (oldHash == newHash) continue;
            int Execute(string sql)
            {
                using var command = conn.CreateCommand();
                command.Transaction = tx;
                command.CommandText = sql;
                command.Parameters.AddWithValue("$bot", oldBot.Id);
                command.Parameters.AddWithValue("$old", oldHash);
                command.Parameters.AddWithValue("$new", newHash);
                command.Parameters.AddWithValue("$previousSource", prior.Id);
                command.Parameters.AddWithValue("$nextSource", next.Id);
                return command.ExecuteNonQuery();
            }
            updated += Execute("""
                UPDATE replies SET source=$nextSource WHERE source=$previousSource
                AND event IN (SELECT id FROM events WHERE bot=$bot AND policy=$old)
                """);
            updated += Execute("UPDATE events SET policy=$new WHERE bot=$bot AND policy=$old");
            updated += Execute("""
                UPDATE standing_drafts SET policy=$new, source=$nextSource
                WHERE bot=$bot AND source=$previousSource AND policy=$old
                """);
        }
        tx.Commit();
        return updated;
    }
}
