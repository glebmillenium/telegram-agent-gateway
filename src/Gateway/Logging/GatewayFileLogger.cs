using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;

namespace TelegramGateway;

/// <summary>Writes only known gateway events and typed metadata. Message text, exception details and scopes are never rendered.</summary>
public sealed class GatewayFileLogger : ILoggerProvider
{
    private const long MaxBytes = 1_048_576;
    private readonly string path;
    private readonly object gate = new();
    private readonly HashSet<string> botIds;
    private readonly HashSet<string> routeIds;
    private bool closed;

    public GatewayFileLogger(GatewayConfig config)
    {
        path = Path.Combine(config.StateDirectory, "gateway.log");
        botIds = config.Bots.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        routeIds = config.Bots.SelectMany(b => b.Routes).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        Append(LogLevel.Information, "journal_opened");
    }

    public ILogger CreateLogger(string categoryName) => categoryName switch
    {
        "TelegramGateway.TelegramPoller" or "TelegramGateway.RouteWorker" or "TelegramGateway.ReplyService" => new Writer(this),
        _ => NullLogger.Instance
    };

    private void Append(LogLevel level, string message)
    {
        var line = $"{DateTimeOffset.UtcNow:O} {level} {message}{Environment.NewLine}";
        lock (gate)
        {
            if (closed) return;
            var log = new FileInfo(path);
            if (log.Exists && log.Length + Encoding.UTF8.GetByteCount(line) > MaxBytes)
                File.Move(path, path + ".1", overwrite: true);
            File.AppendAllText(path, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private void TryAppend(LogLevel level, string message)
    {
        try { Append(level, message); }
        catch (IOException) { /* A full disk or an editor holding the log must not trigger a route retry. */ }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            TryAppend(LogLevel.Information, "journal_closed");
            closed = true;
        }
    }

    private sealed class Writer(GatewayFileLogger file) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level is >= LogLevel.Information and <= LogLevel.Critical;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level) || state is not IReadOnlyList<KeyValuePair<string, object?>> fields) return;
            string? label = null;
            var details = new StringBuilder();
            foreach (var (key, value) in fields)
            {
                switch (key)
                {
                    case "{OriginalFormat}":
                        label = (value as string) switch
                        {
                            "Telegram poll rejected for {Bot}. API error {Code}." => "poll_rejected",
                            "Telegram poll failed for {Bot} ({Category})." => "poll_failed",
                            "Callback {Route} is {State}" => "callback",
                            "Bot {Bot} route {Route} attempt {Attempt} is {State}" => "route",
                            "Bot {Bot} reply attempt {Attempt} is {State}" => "reply",
                            _ => null
                        };
                        break;
                    case "Bot" when value is string bot && file.botIds.Contains(bot):
                        details.Append($" bot={bot}");
                        break;
                    case "Route" when value is string route && file.routeIds.Contains(route):
                        details.Append($" route={route}");
                        break;
                    case "Code" when value is int code and >= 400 and <= 599:
                        details.Append($" code={code}");
                        break;
                    case "Attempt" when value is int attempt and >= 1 and <= 10:
                        details.Append($" attempt={attempt}");
                        break;
                    case "State" when value is "delivered" or "sent" or "queued" or "unknown" or "rejected" or "failed" or "attention" or "revoked":
                        details.Append($" state={value}");
                        break;
                }
            }
            if (label != null) file.TryAppend(level, label + details);
        }
    }
}
