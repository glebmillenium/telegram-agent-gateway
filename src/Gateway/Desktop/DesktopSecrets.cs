using System.Security.Cryptography;
using System.Text.Json;

namespace GatewayTray;

internal static class DesktopSecrets
{
    internal static void Load(string config)
    {
        var path = Path.ChangeExtension(Path.GetFullPath(config), "secrets.dpapi");
        if (!File.Exists(path)) return;
        var clear = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            // Generated for the active Windows user; never log the contents.
            var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(clear)
                ?? throw new InvalidDataException("Empty desktop credential store.");
            foreach (var (key, value) in entries)
            {
                if (!key.StartsWith("TGNET_", StringComparison.Ordinal))
                    throw new InvalidDataException("Unexpected desktop credential name.");
                Environment.SetEnvironmentVariable(key, value);
            }
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}