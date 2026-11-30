using Microsoft.Extensions.Logging;
using TelegramGateway;

namespace Gateway.Tests;

public sealed class GatewayFileLoggerTests
{
    [Fact]
    public void OnlyKnownOperationalMetadataReachesTheBoundedJournal()
    {
        var directory = Directory.CreateTempSubdirectory("gateway-log-test-");
        try
        {
            var config = new GatewayConfig
            {
                StateDirectory = directory.FullName,
                Bots = [new BotConfig { Id = "test", TokenEnv = "TGNET_UNUSED" }]
            };
            var path = Path.Combine(directory.FullName, "gateway.log");
            using (var seed = File.Create(path)) seed.SetLength(1_048_576);
            using (var provider = new GatewayFileLogger(config))
            {
                var poller = provider.CreateLogger("TelegramGateway.TelegramPoller");
                poller.LogWarning(new IOException("private text"), "Telegram poll failed for {Bot} ({Category}).", "test", "https://example.invalid/secret");
                poller.LogWarning("private content {Token}", "never-store-this-token");
                provider.CreateLogger("System.Net.Http.HttpClient").LogWarning("Telegram poll rejected for {Bot}. API error {Code}.", "test", 429);
            }
            Assert.Equal(1_048_576, new FileInfo(path + ".1").Length);
            var log = File.ReadAllText(path);
            Assert.Contains("poll_failed bot=test", log);
            Assert.Contains("journal_closed", log);
            Assert.DoesNotContain("private", log);
            Assert.DoesNotContain("secret", log);
            Assert.DoesNotContain("token", log);
            Assert.DoesNotContain("poll_rejected", log);
        }
        finally { directory.Delete(recursive: true); }
    }
}
