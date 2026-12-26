using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace TelegramGateway;

public sealed class GroupMemberships(GatewayConfig config, GatewayStore store, TelegramTransport telegram,
    GatewayListener listener, IHostApplicationLifetime lifetime) : BackgroundService
{
    private readonly Channel<long> discovered = Channel.CreateUnbounded<long>();
    internal GatewayStore Store => store;
    internal void Discovered(long chat) => discovered.Writer.TryWrite(chat);

    internal async Task RefreshAsync(long chat, CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        await Task.WhenAll(config.Bots.Select(bot => telegram.CheckMembershipAsync(bot, chat, active.Token)));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await listener.WaitAsync(stoppingToken);
        await Task.WhenAll(DiscoverAsync(stoppingToken), SweepAsync(stoppingToken));
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        await foreach (var chat in discovered.Reader.ReadAllAsync(ct))
            await RefreshAsync(chat, ct);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        // Polling already verifies every scoped pair on startup. Include the other bots too,
        // so adding a bot to the configuration does not require waiting for a new message.
        foreach (var chat in store.GroupChats())
        {
            var others = config.Bots.Where(bot => !TelegramIngress.Scopes(bot).OfType<JsonObject>()
                .Any(scope => TelegramIngress.Number(scope["chat_id"], -TelegramIngress.MaxId, -1) == chat));
            await Task.WhenAll(others.Select(bot => telegram.CheckMembershipAsync(bot, chat, ct)));
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        while (await timer.WaitForNextTickAsync(ct))
            foreach (var chat in store.GroupChats()) await RefreshAsync(chat, ct);
    }
}
