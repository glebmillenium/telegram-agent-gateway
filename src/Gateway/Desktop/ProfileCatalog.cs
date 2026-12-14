using System.Text.Json;

namespace GatewayTray;

internal sealed record BotProfile(string Id, string Role, string Tone, string[] SkillRefs, string? Source);
internal sealed record ProfileCatalog(int SchemaVersion, int Version, string Status, BotProfile[] Profiles)
{
    internal static async Task<ProfileCatalog> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, useAsync: true);
        var catalog = await JsonSerializer.DeserializeAsync<ProfileCatalog>(stream,
            new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
        if (catalog is null || catalog.SchemaVersion != 1 || catalog.Version < 0 ||
            string.IsNullOrWhiteSpace(catalog.Status) || catalog.Profiles is null ||
            catalog.Profiles.Any(profile => profile is null ||
                string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Role) ||
                string.IsNullOrWhiteSpace(profile.Tone) || profile.SkillRefs is null ||
                profile.SkillRefs.Any(string.IsNullOrWhiteSpace)) ||
            catalog.Profiles.Select(profile => profile.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalog.Profiles.Length)
            throw new InvalidDataException("Invalid profile catalog.");
        return catalog;
    }
}
