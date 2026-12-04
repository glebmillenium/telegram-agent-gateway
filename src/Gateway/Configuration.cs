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
    public long? AgentChat { get; init; }
    public int? AgentTopic { get; init; }
    public string ApiBase => $"http://127.0.0.1:{Port}";

    public static GatewayConfig Load(string file, bool verifyRouteEnvironment = true)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        var root = JsonNode.Parse(File.ReadAllText(file));
        if (root?["bots"] is JsonArray bots)
        {
            foreach (var bot in bots.OfType<JsonObject>())
            {
                JsonObject? nested = null;
                foreach (var item in bot.ToArray())
                {
                    if (item.Key is not ("username" or "expected_bot_id" or "scopes" or "allowed_sender_ids" or "api_base" or "min_message_id"))
                        continue;
                    if (bot.ContainsKey("options")) throw new InvalidDataException("Do not mix flat and nested bot fields.");
                    nested ??= new JsonObject();
                    bot.Remove(item.Key);
                    nested.Add(item.Key, item.Value);
                }
                if (nested is not null) bot.Add("options", nested);
                if (bot["routes"] is JsonArray routes)
                {
                    foreach (var route in routes.OfType<JsonObject>())
                        NormalizeRouteOptions(route);
                }
            }
        }
        var config = root?.Deserialize<GatewayConfig>(options)
            ?? throw new InvalidDataException("Missing configuration");
        config.StateDirectory = Path.GetFullPath(config.StateDirectory, Path.GetDirectoryName(Path.GetFullPath(file))!);
        config.Validate(verifyRouteEnvironment);
        return config;
    }

    // Keep the existing internal representation so stored event fingerprints do not change.
    private static void NormalizeRouteOptions(JsonObject route)
    {
        JsonObject? nested = null;
        foreach (var item in route.ToArray())
        {
            if (item.Key is not ("channel" or "app_id" or "bot_id" or "token_env" or
                "url" or "url_env" or "bearer_env" or "authorization_env" or "accept_status" or
                "executable" or "reply_token_env" or "timeout_seconds" or "max_attempts" or "retry_seconds"))
                continue;
            if (route.Any(property => string.Equals(property.Key, "options", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Do not mix flat and nested route fields.");
            nested ??= new JsonObject();
            route.Remove(item.Key);
            nested.Add(item.Key, item.Value);
        }
        if (nested is not null) route.Add("options", nested);
    }

    public void Validate() => Validate(true);

    private void Validate(bool verifyRouteEnvironment)
    {
        if (Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(StateDirectory))
            throw new InvalidDataException("Invalid port or stateDirectory");
        if ((AgentChat is null) != (AgentTopic is null) ||
            AgentChat is >= 0 or < -TelegramIngress.MaxId || AgentTopic is <= 0)
            throw new InvalidDataException("Agent channel requires an exact group and topic.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var botTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceSecrets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configuredBearers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bot in Bots)
        {
            if (!ValidId(bot.Id) || !ids.Add(bot.Id) || !ValidEnv(bot.TokenEnv) || !botTokens.Add(bot.TokenEnv))
                throw new InvalidDataException("Invalid or duplicate bot identity");
            var routeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var route in bot.Routes)
            {
                if (!ValidId(route.Id) || !routeIds.Add(route.Id) || route.Type is not ("slack" or "webhook" or "codex"))
                    throw new InvalidDataException("Invalid or duplicate route");
                                if (route.AgentOnly && (route.Type != "webhook" || AgentTopic is null || route.TopicId != AgentTopic))
                    throw new InvalidDataException("Agent-only route must be a webhook inside the agent topic.");
                if (route.TopicId is <= 0)
                    throw new InvalidDataException("A route topic must be positive");
                if (verifyRouteEnvironment) RouteOptions.ValidateDefinition(route);
                if (route.MaxAttempts is < 1 or > 10 || route.RetrySeconds is < 1 or > 3600 || route.TimeoutSeconds is < 1 or > 240)
                    throw new InvalidDataException("Invalid route retry/timeout");
                if (route.Type == "codex" && route.Options.ContainsKey("reply_token_env") && !bot.EffectiveReplySources.Any(s => s.TokenEnv == (string?)route.Options["reply_token_env"]))
                    throw new InvalidDataException("Codex callback requires a reply source for this bot");
            }
            TelegramIngress.ValidateOptions(bot);
            bot.AgentChat = AgentChat is long group &&
                TelegramIngress.Scopes(bot).Any(s => (long?)s?["chat_id"] == group) ? AgentChat : null;
            bot.AgentTopic = bot.AgentChat is not null ? AgentTopic : null;
            if (!usernames.Add(TelegramIngress.Name(bot)))
                throw new InvalidDataException("Each Telegram username must belong to one bot");
            if (bot.ReplyTokenEnv is not null && bot.ReplySources.Count != 0)
                throw new InvalidDataException("Choose a bot reply key or named reply sources, not both.");
            var sourceIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in bot.EffectiveReplySources)
            {
                if (!ValidId(source.Id) || !sourceIds.Add(source.Id) || !ValidEnv(source.TokenEnv) || !sourceSecrets.Add(source.TokenEnv))
                    throw new InvalidDataException("Invalid or shared reply credentials");
                if (source.VerifiedSlackRoute is { } slackRoute &&
                    !bot.Routes.Any(route => route.Id == slackRoute && route.Type == "slack"))
                    throw new InvalidDataException("Verified reply source requires a configured Slack route");
                if (source.WebhookRoute is { } webhookRoute &&
                    (source.VerifiedSlackRoute is not null ||
                     !bot.Routes.Any(route => route.Id == webhookRoute && route.Type == "webhook")))
                    throw new InvalidDataException("A Grok reply source must be bound to its webhook route.");
                if ((source.StandingChat is null) != (source.StandingTopic is null) ||
                    source.StandingChat is { } standingChat &&
                    (source.VerifiedSlackRoute is not null || source.StandingTopic is not > 0 ||
                    !TelegramIngress.AllowsScope(bot, standingChat, source.StandingTopic)))
                    throw new InvalidDataException("A standing sender requires an exact bot and topic scope.");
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
    [JsonIgnore] internal long? AgentChat { get; set; }
    [JsonIgnore] internal int? AgentTopic { get; set; }
    public JsonObject Options { get; init; } = new();
    public List<RouteConfig> Routes { get; init; } = [];
    public List<ReplySource> ReplySources { get; init; } = [];
    public string? ReplyTokenEnv { get; init; }
    public StandingDestination? StandingDestination { get; init; }
    [JsonIgnore] internal IReadOnlyList<ReplySource> EffectiveReplySources
    {
        get
        {
            if (ReplySources.Count != 0) return ReplySources;
            var env = ReplyTokenEnv ?? "TGNET_REPLY_" + Id.ToUpperInvariant();
            var slack = Routes.FirstOrDefault(r => r.Type == "slack")?.Id;
            return [new ReplySource((slack ?? Id) + "_reply", env, slack, StandingDestination?.ChatId, StandingDestination?.TopicId) { DirectReply = true }];
        }
    }
    // Bind stored events to the original policy and destinations across restarts.
    public string Fingerprint() => Hash.Of(JsonSerializer.Serialize(new { Id, TokenEnv, Options, Routes = Routes.Where(r => !r.AgentOnly), ReplySources = EffectiveReplySources }));
}

public sealed class RouteConfig
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public JsonObject Options { get; init; } = new();
    public int? TopicId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool AgentOnly { get; init; }
    [JsonIgnore] public int MaxAttempts => (int?)Options["max_attempts"] ?? 3;
    [JsonIgnore] public int RetrySeconds => (int?)Options["retry_seconds"] ?? 5;
    [JsonIgnore] public int TimeoutSeconds => (int?)Options["timeout_seconds"] ?? (Type == "codex" ? 200 : 20);
}

public sealed record ReplySource(string Id, string TokenEnv, string? VerifiedSlackRoute = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? StandingChat = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StandingTopic = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WebhookRoute = null)
{
    [JsonIgnore] internal bool DirectReply { get; init; }
}
public sealed record StandingDestination(long ChatId, int TopicId);

public sealed record DeliveryContext(JsonObject Event, RouteConfig Route, string DeliveryId, string ApiBase)
{
    public IReadOnlyList<JsonObject> History { get; init; } = [];
}

internal static class Hash
{
    public static string Of(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
