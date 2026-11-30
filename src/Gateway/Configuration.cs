using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TelegramGateway;

public sealed class GatewayConfig
{
    public int Port { get; init; } = 8876;
    public string StateDirectory { get; set; } = "state/dotnet-sidecar";
    public List<BotConfig> Bots { get; init; } = [];
    public string ApiBase => $"http://127.0.0.1:{Port}";

    public static GatewayConfig Load(string file)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        var config = JsonSerializer.Deserialize<GatewayConfig>(File.ReadAllText(file), options)
            ?? throw new InvalidDataException("Missing configuration");
        config.StateDirectory = Path.GetFullPath(config.StateDirectory, Path.GetDirectoryName(Path.GetFullPath(file))!);
        config.Validate();
        return config;
    }

    public void Validate()
    {
        if (Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(StateDirectory))
            throw new InvalidDataException("Invalid port or stateDirectory");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var botTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceSecrets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configuredBearers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bot in Bots)
        {
            if (!ValidId(bot.Id) || !ids.Add(bot.Id) || !ValidEnv(bot.TokenEnv) || !botTokens.Add(bot.TokenEnv) || bot.InitialOffset < 0)
                throw new InvalidDataException("Invalid or duplicate bot identity");
            var routeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var route in bot.Routes)
            {
                if (!ValidId(route.Id) || !routeIds.Add(route.Id) || route.Type is not ("slack" or "webhook" or "codex"))
                    throw new InvalidDataException("Invalid or duplicate route");
                RouteOptions.ValidateDefinition(route);
                if (route.MaxAttempts is < 1 or > 10 || route.RetrySeconds is < 1 or > 3600 || route.TimeoutSeconds is < 1 or > 240)
                    throw new InvalidDataException("Invalid route retry/timeout");
                if (route.Type == "codex" && route.Options.ContainsKey("reply_token_env") && !bot.ReplySources.Any(s => s.TokenEnv == (string?)route.Options["reply_token_env"]))
                    throw new InvalidDataException("Codex callback requires a reply source for this bot");
            }
            TelegramIngress.ValidateOptions(bot);
            if (!usernames.Add(TelegramIngress.Name(bot)))
                throw new InvalidDataException("Each Telegram username must belong to one bot");
            var sourceIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in bot.ReplySources)
            {
                if (!ValidId(source.Id) || !sourceIds.Add(source.Id) || !ValidEnv(source.TokenEnv) || !sourceSecrets.Add(source.TokenEnv))
                    throw new InvalidDataException("Invalid or shared reply credentials");
                var value = Environment.GetEnvironmentVariable(source.TokenEnv);
                if (!string.IsNullOrEmpty(value) && (!Regex.IsMatch(value, @"\A[A-Za-z0-9._~+/=-]{16,8192}\z") || !configuredBearers.Add(value)))
                    throw new InvalidDataException("Invalid or shared reply bearer");
            }
        }
    }

    public static bool ValidId(string id) => Regex.IsMatch(id, @"\A[a-z][a-z0-9_]{0,63}\z");
    internal static bool ValidEnv(string name) => Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z");
}

public sealed class BotConfig
{
    public required string Id { get; init; }
    public required string TokenEnv { get; init; }
    public bool Polling { get; init; }
    public long InitialOffset { get; init; }
    public JsonObject Options { get; init; } = new();
    public List<RouteConfig> Routes { get; init; } = [];
    public List<ReplySource> ReplySources { get; init; } = [];
    // Bind stored events to the original policy and destinations across restarts.
    public string Fingerprint() => Hash.Of(JsonSerializer.Serialize(new { Id, TokenEnv, Options, Routes, ReplySources }));
}

public sealed class RouteConfig
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public JsonObject Options { get; init; } = new();
    [JsonIgnore] public int MaxAttempts => (int?)Options["max_attempts"] ?? 3;
    [JsonIgnore] public int RetrySeconds => (int?)Options["retry_seconds"] ?? 5;
    [JsonIgnore] public int TimeoutSeconds => (int?)Options["timeout_seconds"] ?? (Type == "codex" ? 200 : 20);
}

public sealed record ReplySource(string Id, string TokenEnv);
public sealed record DeliveryContext(JsonObject Event, RouteConfig Route, string DeliveryId, string ApiBase)
{
    public IReadOnlyList<JsonObject> History { get; init; } = [];
}

internal static class Hash
{
    public static string Of(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
