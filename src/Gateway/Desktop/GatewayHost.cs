namespace GatewayTray;

internal sealed class GatewayHost(TelegramGateway.GatewayConfig config) : IAsyncDisposable
{
    private WebApplication? app;

    internal TelegramGateway.GroupMemberships? Memberships =>
        Running ? app!.Services.GetRequiredService<TelegramGateway.GroupMemberships>() : null;

    internal bool Running =>
        app is { } current && !current.Lifetime.ApplicationStopping.IsCancellationRequested;

    internal async Task StartAsync(CancellationToken cancellation)
    {
        if (Running) return;
        await StopAsync().ConfigureAwait(false);
        var next = TelegramGateway.GatewayApp.Build(config);
        try
        {
            await next.StartAsync(cancellation).ConfigureAwait(false);
            app = next;
        }
        catch
        {
            await next.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task StopAsync()
    {
        if (app is not { } current) return;
        try { await current.StopAsync().ConfigureAwait(false); }
        finally
        {
            try { await current.DisposeAsync().ConfigureAwait(false); }
            finally { app = null; }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}