using System.Text.Json.Nodes;

namespace TelegramGateway;

internal sealed record DeliveryReactionJob(string Bot, long Chat, long Message, StoredEvent Event);

public sealed partial class GatewayStore
{
    private void InitializeDeliveryReactions()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS delivery_reaction_cursor(
                singleton INTEGER PRIMARY KEY CHECK(singleton=1), last_trace INTEGER NOT NULL);
            -- On first startup, do not mark messages already delivered by earlier releases.
            INSERT OR IGNORE INTO delivery_reaction_cursor (singleton,last_trace)
                VALUES (1, (SELECT COALESCE(MAX(rowid),0) FROM trace));
            CREATE TABLE IF NOT EXISTS delivery_reactions(
                bot TEXT NOT NULL, chat INTEGER NOT NULL, mid INTEGER NOT NULL,
                event TEXT NOT NULL REFERENCES events(id), state TEXT NOT NULL DEFAULT 'queued',
                error TEXT, PRIMARY KEY(bot,chat,mid));
            CREATE INDEX IF NOT EXISTS delivery_reaction_pending ON delivery_reactions(state);
            CREATE INDEX IF NOT EXISTS delivery_reaction_event ON delivery_reactions(event);
            UPDATE delivery_reactions SET state='unknown',error='interrupted' WHERE state='sending';
            """);
    }

    private void DiscoverDeliveryReactions()
    {
        // Read a bounded page of committed route results. Never add a network call
        // or a dependency on Telegram reaction status to the main delivery path.
        var after = (long)Scalar("SELECT last_trace FROM delivery_reaction_cursor WHERE singleton=1")!;
        if (Scalar("SELECT MAX(id) FROM (SELECT rowid AS id FROM trace WHERE rowid>$p0 ORDER BY rowid LIMIT 100)", after)
            is not long last) return;
        Execute("""
            INSERT OR IGNORE INTO delivery_reactions(bot,chat,mid,event)
            SELECT e.bot,e.chat,e.mid,e.id FROM trace t JOIN events e ON e.id=t.event
                WHERE t.rowid>$p0 AND t.rowid<=$p1 AND t.phase='destination_accepted'
                AND json_extract(e.body,'$.type')='telegram.message.created'
                AND json_extract(e.body,'$.data.business_connection_id') IS NULL
                AND json_extract(e.body,'$.data.guest_query_id') IS NULL
            ORDER BY t.rowid
            """, after, last);
        Execute("UPDATE delivery_reaction_cursor SET last_trace=$p0 WHERE singleton=1", last);
    }

    internal DeliveryReactionJob? ClaimDeliveryReaction() => Write<DeliveryReactionJob?>(() =>
    {
        DiscoverDeliveryReactions();
        using var command = Command("""
            SELECT bot,chat,mid,event FROM delivery_reactions WHERE state='queued' ORDER BY rowid LIMIT 1
            """);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var bot = reader.GetString(0);
        var chat = reader.GetInt64(1);
        var mid = reader.GetInt64(2);
        var id = reader.GetString(3);
        reader.Close();
        var original = Event(id);
        if (original is null)
        {
            Execute("UPDATE delivery_reactions SET state='failed',error='missing_event' WHERE event=$p0", id);
            return null;
        }
        Execute("UPDATE delivery_reactions SET state='sending' WHERE event=$p0 AND state='queued'", id);
        return new(bot, chat, mid, original);
    });

    internal void FinishDeliveryReaction(DeliveryReactionJob job, string state, string? error = null) =>
        Write(() => Execute("""
            UPDATE delivery_reactions SET state=$p3,error=$p4
            WHERE bot=$p0 AND chat=$p1 AND mid=$p2 AND state='sending'
            """, job.Bot, job.Chat, job.Message, state, error));

    private JsonObject? DeliveryReactionStatus(string eventId) =>
        Rows("""
            SELECT state,error FROM delivery_reactions WHERE event=$p0
            """, eventId).FirstOrDefault() is JsonObject status ? new JsonObject
        {
            ["emoji"] = TelegramTransport.DeliveryReactionEmoji,
            ["state"] = status["state"]?.DeepClone(),
            ["error"] = status["error"]?.DeepClone()
        } : null;
}

public sealed class DeliveryReactionWorker(GatewayConfig config, GatewayStore store, TelegramTransport telegram,
    ILogger<DeliveryReactionWorker> logger, GatewayListener listener) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await listener.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await DispatchOnceAsync(stoppingToken)) await Task.Delay(500, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                // Optional marker failures cannot bring down the host or retry the message.
                logger.LogWarning("Telegram delivery reaction queue temporarily unavailable.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    public async Task<bool> DispatchOnceAsync(CancellationToken ct)
    {
        if (store.ClaimDeliveryReaction() is not { } job) return false;
        var bot = config.Bots.FirstOrDefault(b => b.Id == job.Bot);
        if (bot is null || !EventAccess.Allows(store, bot, job.Event))
        {
            store.FinishDeliveryReaction(job, "revoked", "policy_changed");
            return true;
        }

        string state, error;
        try
        {
            await telegram.SetDeliveryReactionAsync(bot, job.Event, ct);
            store.FinishDeliveryReaction(job, "applied");
            return true;
        }
        catch (TelegramRejectedException failure) when (failure.Code is >= 400 and < 500)
        {
            state = "failed";
            error = $"telegram_{failure.Code}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            state = "unknown";
            error = "interrupted";
        }
        catch (Exception)
        {
            state = "unknown";
            error = "telegram_reaction_unconfirmed";
        }
        store.FinishDeliveryReaction(job, state, error);
        return true;
    }
}
