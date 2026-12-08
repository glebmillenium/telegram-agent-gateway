using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace TelegramGateway;

internal static class GatewayCli
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var bot, var operation] || bot is not ("ada" or "linus" or "alan" or "atlas" or "kira" or "sofi") ||
            operation is not ("ping" or "get_routed_event" or "reply_to_routed_event" or "get_routed_event_status" or "send_agent_message" or "get_agent_inbox" or "reply_to_agent_event" or "get_agent_event_status" or "send_message" or "get_attachment"))
        {
            Console.Error.WriteLine("Usage: Gateway call <bot> <operation>; arguments JSON on stdin (except ping and get_agent_inbox).");
            return 2;
        }
        if (!OperatingSystem.IsWindows()) {
            Console.Error.WriteLine("Gateway call requires Windows credentials.");
            return 1;
        }
        try
        {
            Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            JsonObject fields = new();
            if (operation is not ("ping" or "get_agent_inbox"))
            {
                char[] input = new char[32769];
                var read = await Console.In.ReadBlockAsync(input.AsMemory(), timeout.Token);
                if (read == input.Length || JsonNode.Parse(new string(input,0,read)) is not JsonObject requested)
                    return 2;
                fields = requested;
            }
            string? outputPath = null;
            if (operation == "get_attachment")
            {
                if (fields["output_path"] is not JsonValue path || !path.TryGetValue<string>(out var selected) ||
                    string.IsNullOrWhiteSpace(selected) || !Path.IsPathFullyQualified(selected))
                {
                    Console.Error.WriteLine("get_attachment requires an absolute output_path.");
                    return 2;
                }
                outputPath = selected;
                fields.Remove("output_path");
            }
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kira-gateway-secrets");
            var buffer = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(directory,bot switch{"kira"=>"csharp-reply.dpapi","sofi"=>"csharp-sofi-reply.dpapi",_=>$"csharp-grok-{bot}.dpapi"})), null, DataProtectionScope.CurrentUser);
            try
            {
                using var handler = new HttpClientHandler { UseProxy=false, AllowAutoRedirect=false };
                using var http = new HttpClient(handler);
                using var request = new HttpRequestMessage(HttpMethod.Post, outputPath is null
                    ? "http://127.0.0.1:8765/mcp" : "http://127.0.0.1:8765/local/attachment");
                                var token=Encoding.UTF8.GetString(buffer).TrimStart('\uFEFF');
                if(bot is "kira" or "sofi") token=(string?)JsonNode.Parse(token)?["bearer"] ?? throw new InvalidDataException();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Content = new StringContent((outputPath is not null ? fields : new JsonObject
                {
                    ["jsonrpc"]="2.0", ["id"]="gateway-local", ["method"]="tools/call",
                    ["params"]=new JsonObject { ["name"]=operation, ["arguments"]=fields }
                }).ToJsonString(),Encoding.UTF8,"application/json");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    if (outputPath is not null && response.Content.Headers.ContentType?.MediaType == "application/json")
                        Console.Error.WriteLine(await response.Content.ReadAsStringAsync(timeout.Token));
                    else Console.Error.WriteLine($"Gateway HTTP {(int)response.StatusCode}");
                    return 1;
                }
                if (outputPath is not null)
                {
                    if (response.Content.Headers.ContentType?.MediaType != "application/octet-stream") throw new InvalidDataException();
                    var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    await using var file = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await file.WriteAsync(bytes, timeout.Token);
                    await file.FlushAsync(timeout.Token);
                    Console.WriteLine(new JsonObject { ["status"]="ok", ["path"]=outputPath, ["bytes"]=bytes.Length }.ToJsonString());
                    return 0;
                }
                var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                if ((string?)answer?["id"] != "gateway-local" || answer?["result"]?["structuredContent"] is not JsonObject result)
                    throw new InvalidDataException();
                Console.WriteLine(result.ToJsonString());
                return (bool?)answer["result"]?["isError"] == false &&
                    (operation is not ("reply_to_routed_event" or "reply_to_agent_event" or "send_agent_message" or "send_message") || (string?)result["status"] == "sent") ? 0 : 1;
            }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Gateway request not confirmed: {ex.GetType().Name}");
            return 1;
        }
    }
}
