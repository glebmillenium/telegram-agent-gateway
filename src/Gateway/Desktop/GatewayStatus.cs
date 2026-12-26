using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GatewayTray;

internal enum GatewayCommand { Start, Stop, Restart }
internal sealed record GatewaySnapshot(bool Running, bool Healthy, string Metrics)
{
    internal bool CanStart => !Running;
    internal bool CanStop => Running;
    internal string Label => Healthy ? "работает" : Running ? "API не отвечает" : "остановлен";
}

internal sealed record BotRoute(string Id, string Username, string Route, string? Bearer);

internal sealed class GatewayStatus(TelegramGateway.GatewayConfig config, GatewayHost host) : IDisposable
{
    internal TelegramGateway.GroupMemberships? Memberships => host.Memberships;
    internal string? ProfileCatalogFile => config.ProfileCatalogFile;
    internal string HistoryDatabase => Path.Combine(config.StateDirectory, "gateway-dotnet.sqlite");
    readonly HttpClient http = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 32768 };

    static string? Field(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static IEnumerable<JsonElement> Items(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];

    static long Count(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

    static long Metric(JsonElement element, string group, string state) =>
        Items(element, group).Where(x => Field(x, "state") == state).Sum(x => Count(x, "count"));

    internal async Task<GatewaySnapshot> Probe(CancellationToken cancellation)
    {
        if (!host.Running) return new(false, false, "");
        try
        {
            var bytes = await http.GetByteArrayAsync(config.ApiBase + "/health", cancellation);
            using var document = JsonDocument.Parse(bytes);
            var data = document.RootElement;
            var healthy = Field(data, "runtime") == "dotnet" && Field(data, "status") == "ok";
            return new(host.Running, healthy, !healthy ? "" :
                $"Накопленные счётчики шлюза: событий {Count(data, "events")}; " +
                $"доставлено {Metric(data, "deliveries", "delivered")}, " +
                $"с неизвестным исходом {Metric(data, "deliveries", "unknown")}; " +
                $"ответов отправлено {Metric(data, "replies", "sent")}, ошибок {Metric(data, "replies", "failed")}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return new(host.Running, false, "");
        }
    }

    internal async Task Change(GatewayCommand command, CancellationToken cancellation)
    {
        if (command is GatewayCommand.Stop or GatewayCommand.Restart)
            await host.StopAsync();
        if (command is GatewayCommand.Start or GatewayCommand.Restart)
            await host.StartAsync(cancellation);
    }

    internal IReadOnlyList<BotRoute> ReadRoutes() => config.Bots.Select(bot => new BotRoute(
        bot.Id, (string?)bot.Options["username"] ?? "",
        string.Join(", ", bot.Routes.Select(route => route.Type switch
        { "slack" => "Slack", "webhook" => "Webhook", _ => "Другой" }).Distinct()),
        bot.EffectiveReplySources.Select(source => Environment.GetEnvironmentVariable(source.TokenEnv))
            .FirstOrDefault(token => !string.IsNullOrEmpty(token)))).ToArray();

    internal async Task<string> Ping(BotRoute bot, CancellationToken cancellation)
    {
        if (bot.Bearer is null) return "Не настроено";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, config.ApiBase + "/mcp");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bot.Bearer);
            request.Content = new StringContent(
                """{"jsonrpc":"2.0","id":"gateway-tray","method":"tools/call","params":{"name":"ping","arguments":{}}}""",
                Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, cancellation);
            if (!response.IsSuccessStatusCode) return "Не отвечает";
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation));
            if (!document.RootElement.TryGetProperty("result", out var envelope) ||
                !envelope.TryGetProperty("structuredContent", out var result)) return "Ответ не подтверждён";
            return Field(result, "status") == "ok" &&
                string.Equals(Field(result, "bot_reference"), bot.Username, StringComparison.OrdinalIgnoreCase)
                ? "API отвечает" : "Ответ не подтверждён";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return "Не отвечает";
        }
    }

    public void Dispose() => http.Dispose();
}