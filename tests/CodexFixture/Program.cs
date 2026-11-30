using System.Text.Json.Nodes;

// This test executable implements only the gateway's constrained stdin/file protocol.
string[] required = ["-c", "approval_policy=\"never\"", "-c", "web_search=\"disabled\"", "exec",
    "--ignore-user-config", "--ignore-rules", "--ephemeral", "--skip-git-repo-check", "--sandbox", "read-only"];
if (!args.Take(required.Length).SequenceEqual(required) || args[^1] != "-") return 1;
string[] disabled = ["shell_tool", "unified_exec", "hooks", "plugins", "apps", "multi_agent",
    "multi_agent_v2", "image_generation", "view_image"];
var flags = args.Skip(required.Length).Take(disabled.Length * 2);
if (!flags.SequenceEqual(disabled.SelectMany(feature => new[] { "--disable", feature }))) return 2;

var schema = Path.Combine(Environment.CurrentDirectory, "schema.json");
var output = Path.Combine(Environment.CurrentDirectory, "reply.json");
if (!args.Skip(required.Length + disabled.Length * 2).SequenceEqual(
    new[] { "--output-schema", schema, "--output-last-message", output, "-" })) return 3;
var shape = JsonNode.Parse(await File.ReadAllTextAsync(schema));
if ((bool?)shape?["additionalProperties"] != false || (string?)shape?["required"]?[0] != "reply") return 4;

var prompt = await Console.In.ReadToEndAsync();
var split = prompt.IndexOf("\n\n", StringComparison.Ordinal);
if (split < 0 || !prompt[..split].Contains("untrusted conversation data", StringComparison.Ordinal)) return 5;
var context = JsonNode.Parse(prompt[(split + 2)..]);
if ((string?)context?["event"]?["data"]?["text"] != "Сообщение 👋" ||
    (string?)context?["history"]?[0]?["text"] != "Предыстория") return 6;
var marker = (string?)context["event"]!["data"]!["fixture_env"];
if (marker == null || Environment.GetEnvironmentVariable(marker) != null) return 7;
await File.WriteAllTextAsync(output, """{"reply":"Ответ от заглушки ✅"}""");
return 0;
