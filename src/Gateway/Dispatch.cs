using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

internal static class EventAccess
{
    internal static bool Allows(GatewayStore? store, BotConfig bot, StoredEvent ev) =>
        ev.Bot == bot.Id && ev.Fingerprint == bot.Fingerprint() && TelegramIngress.CanReply(bot, ev.Envelope) &&
        store?.Absent(bot, (long)ev.Envelope["data"]!["chat_id"]!) != true;
}

public sealed class RouteWorker(GatewayConfig config, GatewayStore store, IEnumerable<IRouteAdapter> adapters,
    LocalReplyClient callbacks, ILogger<RouteWorker> logger, GatewayListener? listener = null) : BackgroundService
{
    private readonly Dictionary<string, IRouteAdapter> byType = adapters.ToDictionary(adapter => adapter.Type);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (listener != null) await listener.WaitAsync(stoppingToken);
        await Task.WhenAll(from bot in config.Bots from route in bot.Routes select RunAsync(bot, route, stoppingToken));
    }

    private async Task RunAsync(BotConfig bot, RouteConfig route, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!await DispatchOnceAsync(bot, route, ct)) await Task.Delay(250, ct);
        }
    }

    private DeliveryContext Context(StoredEvent ev, RouteConfig route) =>
        new(store.PresentWithTopicName(ev.Envelope), route, Hash.Of($"{ev.Envelope["eventId"]}\n{route.Id}"), config.ApiBase);

    public async Task<bool> DispatchOnceAsync(BotConfig bot, RouteConfig route, CancellationToken ct)
    {
        if (route.Type == "codex" && store.NextCallback(bot.Id, route.Id) is {} callback)
        {
            if (!EventAccess.Allows(store, bot, callback.Event))
            {
                store.FinishCallback(callback, "revoked");
                return true;
            }
            try
            {
                await callbacks.SubmitAsync(Context(callback.Event, route), callback.Text, ct);
                store.FinishCallback(callback, "sent");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                var callbackState = callback.Attempts + 1 < route.MaxAttempts ? "queued" : "attention";
                store.FinishCallback(callback, callbackState, route.RetrySeconds);
                logger.LogWarning("Callback {Route} is {State}", route.Id, callbackState);
            }
            return true;
        }

        var job = store.ClaimDelivery(bot.Id, route.Id);
        if (job == null) return false;
        if (!EventAccess.Allows(store, bot, job.Event))
        {
            store.FinishDelivery(job.EventId, route.Id, "revoked", null, "policy_changed");
            return true;
        }

        RouteResult? result = null;
        string state = "delivered";
        string? error = null;
        int delay = 0;
        try
        {
            var context = Context(job.Event, route);
            if (route.Type == "codex") context = context with { History = store.History(job.Event) };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(route.TimeoutSeconds));
            result = await byType[route.Type].DeliverAsync(context, deadline.Token);
        }
        catch (RouteDeliveryException ex)
        {
            error = ex.Message;
            state = ex.Outcome == "retryable" ? job.Attempt < route.MaxAttempts ? "queued" : "rejected" : ex.Outcome;
            delay = Math.Max(route.RetrySeconds, (int)Math.Min(int.MaxValue, Math.Ceiling(ex.RetryAfter?.TotalSeconds ?? 0)));
        }
        catch (Exception)
        {
            state = "unknown";
            error = ct.IsCancellationRequested ? "interrupted" : "transport_unconfirmed";
        }
        var notification = (bool?)job.Event.Envelope["data"]?["notification_only"] == true;
        store.FinishDelivery(job.EventId, route.Id, state, result?.Receipt, error, delay, notification ? null : result?.ReplyText);
        logger.LogInformation("Bot {Bot} route {Route} attempt {Attempt} is {State}", bot.Id, route.Id, job.Attempt, state);
        return true;
    }
}

public sealed class ReplyService(GatewayConfig config, GatewayStore store, TelegramTransport telegram,
    ILogger<ReplyService> logger)
{
    public StoredEvent Authorize(BotConfig bot, string id, ReplySource? source = null)
    {
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_.:-]{1,128}\z") || store.Event(id) is not {} ev || !EventAccess.Allows(store, bot, ev))
            throw new ApiError("event_unavailable", 404);
        if (source?.WebhookRoute is { } route && !store.IsRoutedEvent(id, route))
            throw new ApiError("event_unavailable", 404);
        return ev;
    }

    public async Task<JsonObject> SubmitAsync(BotConfig bot, ReplySource source, string id, string text, string? replyId, CancellationToken ct, bool agent = false)
    {
        var ev = Authorize(bot, id);
        bool fromAgent = (string?)ev.Envelope["data"]?["provenance"] == "gateway_bot";
        if (!(agent && fromAgent) && source.WebhookRoute is { } route && !store.IsRoutedEvent(id, route))
            throw new ApiError("event_unavailable", 404);
        if (!TelegramText.Valid(text))
            throw new ApiError("invalid_text");
        if (replyId != null && !Regex.IsMatch(replyId, @"\A[A-Za-z0-9_.:-]{1,128}\z"))
            throw new ApiError("invalid_reply_id");
        if ((bool?)ev.Envelope["data"]?["notification_only"] == true)
            return new JsonObject { ["eventId"] = id, ["status"] = "notification_only" };
        var key = fromAgent ? "agent_result" : source.VerifiedSlackRoute != null ? "verified_slack_reply" : replyId ?? Hash.Of(text);
        var verifiedRoute = (agent && fromAgent) || source.DirectReply ? null : source.VerifiedSlackRoute;
        var added = store.ReserveReply(id, source.Id, key, text, verifiedRoute, singleReply: source.DirectReply);
        if (store.ClaimReply(id, source.Id, key) is {} job) await SendAsync(job, ct);

        // A competing request or the background worker can own the send. Return its receipt when available.
        var until = Environment.TickCount64 + 30_000;
        var result = store.ReplyResult(id, source.Id, key, !added);
        while ((string?)result["status"] == "sending" && Environment.TickCount64 < until)
        {
            await Task.Delay(40, ct);
            result = store.ReplyResult(id, source.Id, key, !added);
        }
        return result;
    }

    public async Task SendAsync(ReplyJob job, CancellationToken ct)
    {
        var bot = config.Bots.FirstOrDefault(b => b.Id == job.Event.Bot);
        if (bot == null || !bot.EffectiveReplySources.Any(s => s.Id == job.Source) || !EventAccess.Allows(store, bot, job.Event))
        {
            store.FinishReply(job, "revoked", job.Progress, "policy_changed");
            return;
        }
        using var pending = store.TrackText(bot, job.Text);
        var message = new TelegramText(job.Text, job.Progress);
        string state = "sent";
        string? error = null;
        int delay = 0;
        try
        {
            await message.SendAsync(part => telegram.SendReplyAsync(bot, job.Event.Envelope, part, ct),
                receipt => store.SaveReplyPart(job, bot, receipt));
        }
        catch (TelegramRejectedException ex)
        {
            // Only retry where we know Telegram did not accept the post.
            state = (ex.Code == 429 || ex.SafeToRetry) && job.Attempt < 3 ? "queued" : "failed";
            delay = Math.Max(1, ex.RetryAfter ?? 5);
            error = ex.Reason ?? (ex.Code == null ? "telegram_preflight_failed" : $"telegram_{ex.Code}");
        }
        catch (Exception)
        {
            state = "unknown";
            error = "telegram_unconfirmed";
        }
        store.FinishReply(job, state, message.Receipt, error, delay);
        logger.LogInformation("Bot {Bot} reply attempt {Attempt} is {State}", bot.Id, job.Attempt, state);
    }
}

public sealed class ReplyWorker(GatewayStore store, ReplyService replies, GatewayListener listener) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await listener.WaitAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            if (store.ClaimReply() is {} job) await replies.SendAsync(job, ct);
            else await Task.Delay(250, ct);
        }
    }
}
