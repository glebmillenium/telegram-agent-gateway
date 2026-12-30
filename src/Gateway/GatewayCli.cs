using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace TelegramGateway;

internal static class GatewayCli
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var bot, var operation] || bot is not ("ada" or "linus" or "alan" or "atlas" or "kira" or "sofi" or "erica") ||
            operation is not ("ping" or "get_routed_event" or "reply_to_routed_event" or "get_routed_event_status" or "send_agent_message" or "get_agent_inbox" or "reply_to_agent_event" or "get_agent_event_status" or "send_message" or "get_attachment" or "send_document" or "get_document_status" or "reply_visual"))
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
            var textSend = operation is "send_message" or "send_agent_message" or "reply_to_routed_event" or "reply_to_agent_event";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(textSend || operation is "send_document" or "reply_visual" ? 240 : 45));
            JsonObject fields = new();
            if (operation is not ("ping" or "get_agent_inbox"))
            {
                char[] input = new char[textSend ? TelegramText.MaxJsonBytes + 1 : 32769];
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
                using var http = new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan };
                var route = operation switch
                {
                    "send_document" => "/local/document",
                    "get_document_status" => "/local/document-status",
                    "reply_visual" => "/local/visual-reply",
                    "get_attachment" => "/local/attachment",
                    _ => "/mcp"
                };
                using var request = new HttpRequestMessage(HttpMethod.Post,"http://127.0.0.1:8765"+route);
                                var token=Encoding.UTF8.GetString(buffer).TrimStart('\uFEFF');
                if(bot is "kira" or "sofi") token=(string?)JsonNode.Parse(token)?["bearer"] ?? throw new InvalidDataException();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                bool visualFile = operation == "reply_visual" && (string?)fields["kind"] is "sticker" or "gif";
                request.Content = operation == "send_document" || visualFile ? OpenDocumentForm(fields,visualFile) :
                    new StringContent((route != "/mcp" ? fields : new JsonObject
                {
                    ["jsonrpc"]="2.0", ["id"]="gateway-local", ["method"]="tools/call",
                    ["params"]=new JsonObject { ["name"]=operation, ["arguments"]=fields }
                }).ToJsonString(),Encoding.UTF8,"application/json");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    if (route != "/mcp" && response.Content.Headers.ContentType?.MediaType == "application/json")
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
                if (operation is "send_document" or "get_document_status" or "reply_visual")
                {
                    if (answer is not JsonObject documentResult || documentResult["status"] is null) throw new InvalidDataException();
                    Console.WriteLine(documentResult.ToJsonString());
                    return operation == "get_document_status" || (string?)documentResult["status"] == "sent" ? 0 : 1;
                }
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

    private static MultipartFormDataContent OpenDocumentForm(JsonObject fields, bool visual)
    {
        if (fields["input_path"] is not JsonValue path || !path.TryGetValue<string>(out var selected) ||
            !Path.IsPathFullyQualified(selected) || selected.StartsWith(@"\\",StringComparison.Ordinal) ||
            fields.Any(field => visual
                ? field.Key is not ("input_path" or "request_id" or "event_id" or "kind" or "caption")
                : field.Key is not ("input_path" or "request_id" or "event_id" or "chat_id" or "topic_id" or "caption")))
            throw new InvalidDataException("File sending requires an explicit absolute local input_path.");
        var absolute = Path.GetFullPath(selected);
        var filename = Path.GetFileName(absolute);
        var root = Path.GetPathRoot(absolute)!;
        if (!DocumentUploads.SafeFileName(filename) || ReservedWindowsName(filename) ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new InvalidDataException("Invalid local document path.");
        var parent = Path.GetDirectoryName(absolute);
        while (parent is not null && !string.Equals(parent,root,StringComparison.OrdinalIgnoreCase))
        {
            if ((File.GetAttributes(parent)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Document path traverses a Windows reparse point.");
            parent = Path.GetDirectoryName(parent);
        }
        if ((File.GetAttributes(absolute)&(FileAttributes.ReparsePoint|FileAttributes.Directory|FileAttributes.Device))!=0)
            throw new InvalidDataException("send_document requires a regular local file.");
        var multipart = new MultipartFormDataContent();
        try
        {
            foreach (var (key, node) in fields.Where(field => field.Key != "input_path"))
            {
                if (node is not JsonValue value ||
                    key is not ("chat_id" or "topic_id") && !value.TryGetValue<string>(out _))
                    throw new InvalidDataException("Invalid document argument.");
                var data = value.TryGetValue<string>(out var text) ? text : value.ToJsonString();
                multipart.Add(new StringContent(data),key);
            }
            var input = new FileStream(absolute,FileMode.Open,FileAccess.Read,FileShare.Read,65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var file = new StreamContent(input);
            try
            {
                var format = VisualFileFormat.FromName((string?)fields["kind"] ?? "document",filename,visual);
                if (input.Length <= 0 || input.Length > format.MaxBytes)
                    throw new InvalidDataException("Invalid document size.");
                file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                multipart.Add(file,"document",filename);
            }
            catch { file.Dispose(); throw; }
            return multipart;
        }
        catch { multipart.Dispose(); throw; }
    }

    private static bool ReservedWindowsName(string filename)
    {
        var stem = filename.Split('.',2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length==4 && (stem.StartsWith("COM",StringComparison.Ordinal) || stem.StartsWith("LPT",StringComparison.Ordinal)) &&
            "123456789¹²³".Contains(stem[3]);
    }
}
