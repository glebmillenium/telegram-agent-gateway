using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TelegramGateway;

public sealed class TelegramPoller(GatewayConfig config, GatewayStore store, TelegramTransport telegram,
    ILogger<TelegramPoller> logger, GatewayListener listener, GroupMemberships memberships) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await listener.WaitAsync(stoppingToken);
        await Task.WhenAll(config.Bots.Select(bot => RunBotAsync(bot, stoppingToken)));
    }

    private async Task RunBotAsync(BotConfig bot, CancellationToken ct)
    {
        var backoff = 1;
        while (!ct.IsCancellationRequested)
        {
            var retryAfter = 0;
            try
            {
                var offset = store.GetOffset(bot.Id);
                var batch = await telegram.PollAsync(bot, offset,
                    (chat, topic, mid) => store.IsOwnReply(bot.Id, chat, topic, mid), ct,
                    (chat, mid) => store.LookupTelegramMessage(bot.Id, chat, mid),
                    store.LookupReactionParent);
                if (batch.NextOffset != offset)
                {
                    await store.WaitForTextReceipts(batch, ct);
                    foreach (var chat in store.AcceptBatch(bot, batch)) memberships.Discovered(chat);
                    foreach (var updateId in batch.RejectedUpdateIds)
                        logger.LogWarning("Telegram update {UpdateId} rejected for {Bot}: malformed payload.", updateId, bot.Id);
                }
                backoff = 1;
                if (batch.NextOffset == offset) await Task.Delay(250, ct);
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (TelegramRejectedException error)
            {
                retryAfter = error.RetryAfter ?? 0;
                logger.LogWarning("Telegram poll rejected for {Bot}. API error {Code}.", bot.Id, error.Code);
            }
            catch (Exception error)
            {
                // Storage errors and invalid batches keep the old cursor. Do not log bodies, URIs, or tokens.
                logger.LogWarning("Telegram poll failed for {Bot} ({Category}).", bot.Id, error.GetType().Name);
            }
            backoff = Math.Min(60, backoff * 2);
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(retryAfter, backoff)), ct);
        }
    }
}
