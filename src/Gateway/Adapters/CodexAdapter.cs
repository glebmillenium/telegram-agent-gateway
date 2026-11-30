using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace TelegramGateway;

public interface ICodexRunner
{
    Task<string> ReplyAsync(string executable, JsonObject envelope, IReadOnlyList<JsonObject> history, CancellationToken ct);
}

public sealed class CodexAdapter(ICodexRunner runner) : IRouteAdapter
{
    public string Type => "codex";

    public async Task<RouteResult> DeliverAsync(DeliveryContext context, CancellationToken ct)
    {
        var options = context.Route.Options;
        var executable = RouteOptions.Required(options, "executable");
        using var deadline = RouteOptions.Deadline(options, 200, ct);
        var answer = await runner.ReplyAsync(executable, context.Event, context.History, deadline.Token);
        ValidateAnswer(answer);
        var receipt = new JsonObject
        {
            ["completed"] = true, ["reply_sha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(answer)))
        };
        return new RouteResult(receipt, options.ContainsKey("reply_token_env") ? answer : null);
    }

    internal static void ValidateAnswer(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer) || answer.EnumerateRunes().Count() > 4000 || answer.Contains('\0'))
            throw new RouteDeliveryException("unknown", "codex_invalid_reply");
    }
}
