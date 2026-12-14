using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using TelegramGateway;
using Xunit;

namespace Gateway.Tests;

public sealed class AdapterTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }

    private sealed class TestSecret : IDisposable
    {
        internal string Name { get; } = "TGNET_ADAPTER_FIXTURE_" + Guid.NewGuid().ToString("N");
        internal TestSecret(string value) => Environment.SetEnvironmentVariable(Name, value);
        public void Dispose() => Environment.SetEnvironmentVariable(Name, null);
    }

    private static DeliveryContext Context(string type, JsonObject options) => new(
        new JsonObject
        {
            ["eventId"] = "bot:fixture:tg-1--1-42", ["type"] = "telegram.message.created",
            ["data"] = new JsonObject { ["text"] = "Проверка 👋 <!channel> & <@user>" }
        },
        new RouteConfig { Id = "test_route", Type = type, Options = options },
        "fixture-delivery", "http://127.0.0.1:18876");

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    [Theory]
    [InlineData("slack", """{"channel":"CTEST1","app_id":"ATEST1","bot_id":"BTEST1","token_env":"TGNET_TEST_ONLY"}""", true)]
    [InlineData("slack", """{"channel":"CTEST1","app_id":"ATEST1","bot_id":"BTEST1","token_env":"bad-name"}""", false)]
    [InlineData("slack", """{"channel":"CTEST1","app_id":"ATEST1","bot_id":"BTEST1"}""", false)]
    [InlineData("webhook", """{"url":"https://hook.example.test/e","bearer_env":"TGNET_TEST_ONLY"}""", true)]
    [InlineData("webhook", """{"url":"https://hook.example.test/e","authorization_env":"TGNET_TEST_ONLY"}""", true)]
    [InlineData("webhook", """{"url":"https://hook.example.test/e","bearer_env":"B","authorization_env":"A"}""", false)]
    [InlineData("webhook", """{"url":"https://hook.example.test/e"}""", false)]
    [InlineData("webhook", """{"url":"https://127.0.0.1/e","bearer_env":"TGNET_TEST_ONLY"}""", false)]
    [InlineData("webhook", """{"url":"https://hook.example.test/e","bearer_env":"TGNET_TEST_ONLY","exta":true}""", false)]
    [InlineData("codex", """{"executable":"C:/absent/local-fixture/codex.exe"}""", true)]
    [InlineData("codex", """{"executable":"codex.exe"}""", false)]
    public void StartupChecksRouteOptionsWithoutLoadingCredentialsOrConnecting(string type, string json, bool valid)
    {
        var config = new GatewayConfig
        {
            Bots = [new BotConfig
            {
                Id = "fixture", TokenEnv = "TGNET_UNUSED_TOKEN",
                Routes = [new() { Id = "target", Type = type, Options = JsonNode.Parse(json)!.AsObject() }]
            }]
        };
        if (valid) config.Validate();
        else Assert.Throws<InvalidDataException>(config.Validate);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SlackChecksChannelAndReadsBackExactMessage(bool isPrivate, bool wrongApplication)
    {
        using var secret = new TestSecret("xoxb-adapter-fixture");
        var context = Context("slack", new()
        {
            ["channel"] = "CFIXTURE", ["app_id"] = "AFIXTURE", ["bot_id"] = "BFIXTURE", ["token_env"] = secret.Name
        });
        context.Event["data"]!["text"] = string.Concat(Enumerable.Repeat("\u0416\uD83D\uDC40<!channel>&", 4000));
        Assert.True(context.Event.ToJsonString().Length > 40000);
        const string timestamp = "1700000000.000001";
        var posts = 0;
        string? posted = null;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal("Bearer xoxb-adapter-fixture", request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            Assert.Equal("slack.com", uri.Host);
            switch (uri.AbsolutePath)
            {
                case "/api/auth.test": return Json(new { ok = true, bot_id = "BFIXTURE" });
                case "/api/conversations.info": return Json(new { ok = true, channel = new { id = "CFIXTURE", is_private = isPrivate } });
                case "/api/chat.postMessage":
                    var body = (await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!;
                    posts++;
                    foreach (var flag in new[] { "link_names", "mrkdwn", "unfurl_links", "unfurl_media" })
                        Assert.False((bool)body[flag]!);
                    posted = (string)body["text"]!;
                    Assert.DoesNotContain("<!channel>", posted);
                    Assert.True(posted.All(char.IsAscii));
                    Assert.True(JsonNode.DeepEquals(JsonNode.Parse(posted), new JsonObject
                    {
                        ["eventId"] = (string?)context.Event["eventId"], ["type"] = "gateway.event.ref.v1"
                    }));
                    Assert.True(posted.Length < 150);
                    return Json(new { ok = true, channel = "CFIXTURE", ts = timestamp });
                case "/api/conversations.history" when uri.Query.Contains("oldest="):
                    return Json(new { ok = true, messages = Array.Empty<object>() });
                case "/api/conversations.history":
                    return Json(new
                    {
                        ok = true, messages = new[] { new
                        {
                            type = "message", ts = timestamp, text = posted, bot_id = "BFIXTURE",
                            app_id = wrongApplication ? "AOTHER" : "AFIXTURE"
                        } }
                    });
                default: throw new InvalidOperationException("Unexpected fixture call");
            }
        }));
        var adapter = new SlackAdapter(client);
        if (isPrivate && !wrongApplication)
        {
            var receipt = (await adapter.DeliverAsync(context, CancellationToken.None)).Receipt;
            Assert.Equal(timestamp, (string?)receipt["ts"]);
            Assert.Equal("gateway.event.ref.v1", (string?)receipt["payload_kind"]);
        }
        else
        {
            var error = await Assert.ThrowsAsync<RouteDeliveryException>(() => adapter.DeliverAsync(context, CancellationToken.None));
            Assert.Equal(isPrivate ? "unknown" : "rejected", error.Outcome);
        }
        Assert.Equal(isPrivate ? 1 : 0, posts);
    }

    [Theory]
    [InlineData(202, null)]
    [InlineData(403, "rejected")]
    [InlineData(429, "retryable")]
    [InlineData(503, "unknown")]
    public async Task WebhookSendsEnvelopeAndClassifiesResponse(int status, string? expectedOutcome)
    {
        using var secret = new TestSecret("stub-webhook-token");
        var context = Context("webhook", new() { ["url"] = "https://hooks.example.test/v1/in", ["bearer_env"] = secret.Name });
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal("https://hooks.example.test/v1/in", request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(context.DeliveryId, Assert.Single(request.Headers.GetValues("Idempotency-Key")));
            Assert.Equal("Bearer stub-webhook-token", request.Headers.Authorization?.ToString());
            Assert.True(JsonNode.DeepEquals(context.Event, await request.Content!.ReadFromJsonAsync<JsonObject>(ct)));
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(17));
            return response;
        }));
        var adapter = new WebhookAdapter(client);
        if (expectedOutcome is null)
        {
            var result = await adapter.DeliverAsync(context, CancellationToken.None);
            Assert.Equal(status, (int?)result.Receipt["http_status"]);
        }
        else
        {
            var error = await Assert.ThrowsAsync<RouteDeliveryException>(() => adapter.DeliverAsync(context, CancellationToken.None));
            Assert.Equal(expectedOutcome, error.Outcome);
            if (status == 429) Assert.Equal(TimeSpan.FromSeconds(17), error.RetryAfter);
        }
    }

    private sealed class FixtureRunner : ICodexRunner
    {
        public Task<string> ReplyAsync(string executable, JsonObject envelope, IReadOnlyList<JsonObject> history, CancellationToken ct)
        {
            Assert.Equal("fixture-only", executable);
            Assert.Equal("bot:fixture:tg-1--1-42", (string?)envelope["eventId"]);
            Assert.Equal("Раньше", (string?)Assert.Single(history)["text"]);
            return Task.FromResult("Ответ ✅");
        }
    }

    [Theory]
    [InlineData("http://hooks.example.test/event")]
    [InlineData("https://127.0.0.1/event")]
    [InlineData("https://[::1]/event")]
    [InlineData("https://user:password@hooks.example.test/event")]
    public async Task WebhookRejectsInvalidTargetBeforeIO(string url)
    {
        using var client = new HttpClient(new Handler((_, _) => throw new Exception("Unexpected network request")));
        var context = Context("webhook", new() { ["url"] = url });
        var error = await Assert.ThrowsAsync<RouteDeliveryException>(() => new WebhookAdapter(client).DeliverAsync(context, CancellationToken.None));
        Assert.Equal("rejected", error.Outcome);
    }

    [Theory]
    [InlineData("Custom unit-test-token key=1", true)]
    [InlineData("opaque-value", true)]
    [InlineData(" Basic secret", false)]
    [InlineData("Basic secret ", false)]
    [InlineData("Basic secret\r\nX-Bad: value", false)]
    [InlineData("ключ", false)]
    public async Task WebhookUsesValidatedFullAuthorizationHeader(string value, bool valid)
    {
        using var secret = new TestSecret(value);
        var context = Context("webhook", new() { ["url"] = "https://hook.example.test/a", ["authorization_env"] = secret.Name });
        var sent = false;
        using var client = new HttpClient(new Handler((req, _) =>
        {
            sent = true;
            Assert.Equal(value, Assert.Single(req.Headers.NonValidated["Authorization"]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }));
        var adapter = new WebhookAdapter(client);
        if (valid) await adapter.DeliverAsync(context, CancellationToken.None);
        else
        {
            var error = await Assert.ThrowsAsync<RouteDeliveryException>(() => adapter.DeliverAsync(context, CancellationToken.None));
            Assert.Equal("route_credential_unavailable", error.Message);
        }
        Assert.Equal(valid, sent);
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "The local Codex process adapter targets Windows.";
        }
    }

    [WindowsFact]
    public async Task ProcessRunnerStartsOnlyStagedFixtureAndUsesConstrainedProtocol()
    {
        using var marker = new TestSecret("test marker must stay in the gateway process");
        var executable = Path.Combine(AppContext.BaseDirectory, "process-fixture", "codex.exe");
        Assert.True(File.Exists(executable));
        var envelope = new JsonObject
        {
            ["eventId"] = "fixture", ["type"] = "telegram.message.created",
            ["data"] = new JsonObject { ["text"] = "Сообщение 👋", ["fixture_env"] = marker.Name }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var answer = await new ToolFreeCodexRunner().ReplyAsync(executable, envelope,
            [new() { ["text"] = "Предыстория" }], timeout.Token);
        Assert.Equal("Ответ от заглушки ✅", answer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CodexReturnsGeneratedAnswerOnlyForConfiguredReturnPath(bool replyEnabled)
    {
        using var secret = new TestSecret("stub-local-bearer");
        var options = new JsonObject { ["executable"] = "fixture-only" };
        if (replyEnabled) options["reply_token_env"] = secret.Name;
        var context = Context("codex", options) with { History = [new() { ["text"] = "Раньше" }] };
        var result = await new CodexAdapter(new FixtureRunner()).DeliverAsync(context, CancellationToken.None);
        Assert.True((bool)result.Receipt["completed"]!);
        Assert.DoesNotContain("Ответ", result.Receipt.ToJsonString());
        Assert.Equal(replyEnabled ? "Ответ ✅" : null, result.ReplyText);
        if (!replyEnabled) return;

        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal("http://127.0.0.1:18876/local/reply", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer stub-local-bearer", request.Headers.Authorization?.ToString());
            var data = (await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!;
            Assert.Equal(3, data.Count);
            Assert.Equal(context.DeliveryId, (string?)data["reply_id"]);
            Assert.Equal((string?)context.Event["eventId"], (string?)data["eventId"]);
            Assert.Equal("Ответ ✅", (string?)data["text"]);
            return Json(new { status = "sent", receipt = new { message_id = 321 } });
        }));
        var reply = await new LocalReplyClient(client).SubmitAsync(context, result.ReplyText!, CancellationToken.None);
        Assert.Equal(321, (int?)reply["receipt"]?["message_id"]);
    }
}
