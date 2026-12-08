using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramGateway;

internal static class TelegramAttachments
{
    internal static bool IsFileId(string id) =>
        Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,512}\z");

    internal static JsonArray FromMessage(JsonObject message)
    {
        JsonArray files = new();
        foreach (var (kind, node) in message)
        {
            if (kind == "photo" && node is JsonArray photos)
                Add(kind, BestPhoto(photos));
            else if (node is JsonObject single && single["file_id"] is JsonValue)
                Add(kind, single);
            else if (kind == "paid_media" && node is JsonObject container && container["paid_media"] is JsonArray paid)
                foreach (var item in paid.OfType<JsonObject>())
                {
                    if (item["photo"] is JsonArray p) Add("photo", BestPhoto(p));
                    else if (item["video"] is JsonObject v) Add("video", v);
                }
        }
        return files;

        void Add(string kind, JsonObject? source)
        {
            if (source?["file_id"] is not JsonValue field || !field.TryGetValue<string>(out var id) ||
                !IsFileId(id) || files.Count >= 12 ||
                files.OfType<JsonObject>().Any(existing => (string?)existing["file_id"] == id)) return;
            var file = new JsonObject { ["index"] = files.Count, ["kind"] = kind, ["file_id"] = id };
            foreach (var key in new[] { "file_name", "mime_type" })
                if (source[key] is JsonValue val && val.TryGetValue<string>(out var name) && name.Length <= 255)
                    file[key] = name;
            if (source["file_size"] is JsonValue n && n.TryGetValue<long>(out var size) && size >= 0)
                file["file_size"] = size;
            files.Add(file);
        }
    }

    private static JsonObject? BestPhoto(JsonArray photos) => photos.OfType<JsonObject>()
        .Where(p => p["file_id"] is JsonValue v && v.TryGetValue<string>(out var id) && IsFileId(id))
        .OrderByDescending(p => Dimension(p["width"]) * Dimension(p["height"]))
        .FirstOrDefault();

    private static long Dimension(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<int>(out var d) && d > 0 ? d : 0;
}
