using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace TelegramGateway.Tests;

public sealed class IsolationTests
{
    [Fact]
    public void RefusesForeignStateAndSecondWriter()
    {
        var directory = Directory.CreateTempSubdirectory("tg-net-exclusive-");
        try
        {
            var config = new GatewayConfig { StateDirectory = directory.FullName };
            var sentinel = Path.Combine(directory.FullName, "other-application.txt");
            File.WriteAllText(sentinel, "foreign data");
            Assert.Throws<InvalidDataException>(() => new GatewayStore(config));
            Assert.Equal("foreign data", File.ReadAllText(sentinel));
            Assert.Single(directory.GetFiles());
            File.Delete(sentinel);
            using var store = new GatewayStore(config);
            Assert.Throws<IOException>(() => new GatewayStore(config));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void HandoffOffsetOnlySeedsNewBotAndCanNeverRewindDurableProgress()
    {
        var root = Directory.CreateTempSubdirectory("tg-net-cursor-");
        try
        {
            var bot = new BotConfig { Id="handoff", TokenEnv="TGNET_HANDOFF", InitialOffset=55 };
            var cfg = new GatewayConfig { StateDirectory=root.FullName, Bots=[bot] };
            using (var store = new GatewayStore(cfg))
            {
                Assert.Equal(55, store.GetOffset(bot.Id));
                store.AcceptBatch(bot, [], 60);
            }
            using var restored = new GatewayStore(cfg);
            Assert.Equal(60, restored.GetOffset(bot.Id));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task OccupiedApiPortPreventsAnyPollingOrDispatch()
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.ExclusiveAddressUse = true;
        port.Start();
        var directory = Directory.CreateTempSubdirectory("tg-net-busy-port-");
        string env = "TGNET_TEST_PORT_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, "555:FAKE");
        try
        {
            var config = new GatewayConfig
            {
                Port = ((IPEndPoint)port.LocalEndpoint).Port,
                StateDirectory = directory.FullName,
                Bots = [new() { Id="example_bot", TokenEnv=env, Polling=true,
                    Options=JsonNode.Parse("""{"scopes":[{"chat_id":-12345,"topic_id":null}],"allowed_sender_ids":[1]}""")!.AsObject() }]
            };
            var trap = new OutboundTrap();
            await using var app = GatewayApp.Build(config, services => services.AddSingleton(_ => new HttpClient(trap)));
            await Assert.ThrowsAnyAsync<IOException>(() => app.StartAsync());
            Assert.Equal(0, trap.Calls);
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
            directory.Delete(true);
        }
    }

    private sealed class OutboundTrap : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("Unexpected outbound request");
        }
    }
}
