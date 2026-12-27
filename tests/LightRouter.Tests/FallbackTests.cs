using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LightRouter.Configuration;
using Xunit;

namespace LightRouter.Tests;

public class FallbackTests
{
    private static object Request(bool stream = false) => new
    {
        model = "auto",
        stream,
        messages = new[] { new { role = "user", content = "hello" } },
        max_tokens = 64
    };

    private static RouterConfig TwoFreeModels(int maxAttempts = 3)
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true, priority: 300)
            .Model("b", "m2", free: true, priority: 100)
            .MaxAttempts(maxAttempts);
        return config;
    }

    [Fact]
    public async Task RateLimit429_TriggersFallbackAndCooldown()
    {
        var config = TwoFreeModels();
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Error(429, "rate limited", retryAfterSeconds: 60)
            : Mock.Completion(call.ModelId));

        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("b/m2", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Equal(2, transport.CallCount);

        Assert.True(host.Router.Runtime.IsCooling("a", "a::m1", out var remaining, out _));
        Assert.InRange(remaining.TotalSeconds, 50, 61);

        var second = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(3, transport.CallCount);
        Assert.Equal("m2", transport.Calls[2].ModelId);
    }

    [Fact]
    public async Task Cooldown_ExpiresAndModelBecomesEligibleAgain()
    {
        var time = new FakeTimeProvider();
        var config = TwoFreeModels();
        // First attempt for m1 must fail, later m1 calls must succeed.
        int m1Calls = 0;
        var transport = new FakeTransport(call =>
        {
            if (call.ModelId != "m1") return Mock.Completion(call.ModelId);
            m1Calls++;
            return m1Calls == 1 ? Mock.Error(429, "rate limited", 60) : Mock.Completion("m1");
        });

        await using var host = await TestHost.StartAsync(config, transport, time);

        var first = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("b/m2", first.Headers.GetValues("x-lightrouter-model").Single());
        Assert.True(host.Router.Runtime.IsCooling("a", "a::m1", out _, out _));

        time.Advance(TimeSpan.FromSeconds(61));

        var second = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("a/m1", second.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Equal(2, m1Calls);
    }

    [Fact]
    public async Task ServerError503_TriggersFallback()
    {
        var config = TwoFreeModels();
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Error(503, "unavailable")
            : Mock.Completion(call.ModelId));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("b/m2", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task InvalidSuccessBody_TriggersFallback()
    {
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Json("{\"error\":\"provider failed\"}") : Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(TwoFreeModels(), transport);

        var response = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("b/m2", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task TerminalProviderError_DoesNotExposeProviderMessage()
    {
        var transport = new FakeTransport(_ => Mock.Error(400, "secret-account-identifier sk-1234567890123456"));
        await using var host = await TestHost.StartAsync(TwoFreeModels(), transport);

        var response = await host.ChatAsync(Request());
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("secret-account-identifier", body);
        Assert.DoesNotContain("sk-1234567890123456", body);
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task Fallback_IsBoundedByMaxAttempts()
    {
        var config = B.Config(Modes.ZeroCost,
                B.Conn("a", "m1"), B.Conn("b", "m2"), B.Conn("c", "m3"))
            .Model("a", "m1", free: true, priority: 300)
            .Model("b", "m2", free: true, priority: 200)
            .Model("c", "m3", free: true, priority: 100)
            .MaxAttempts(2);

        var transport = new FakeTransport(_ => Mock.Error(503, "down"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task Streaming_FallsBackBeforeFirstFragment()
    {
        var config = TwoFreeModels();
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Stream(new StreamContent(new MemoryStream(Array.Empty<byte>())))
            : Mock.Sse("{\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}"));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request(stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Hi", text);
        Assert.Contains("[DONE]", text);
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task Streaming_NeverRetriesAfterFirstFragmentWasSent()
    {
        var config = TwoFreeModels();
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Stream(new StreamContent(new FailingStream()))
            : Mock.Sse("{\"choices\":[{\"delta\":{\"content\":\"second\"}}]}"));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request(stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("stream_interrupted", text);
        Assert.Single(transport.Calls);
        Assert.Equal("m1", transport.Calls[0].ModelId);
    }

    [Fact]
    public async Task Streaming_EmptyDoneOnly_RetriesSameCandidateNonStreaming()
    {
        // Some gateways answer large tool-heavy prompts with an SSE stream containing only
        // `data: [DONE]`, while the same request succeeds without streaming. The router must
        // not show an empty answer; it bridges the completion back into SSE on the same model.
        var config = TwoFreeModels();
        var transport = new FakeTransport(call =>
        {
            if (call.ModelId != "m1") return Mock.Completion(call.ModelId, "fallback");
            var streaming = call.Json?["stream"]?.GetValue<bool>() == true;
            return streaming ? Mock.Sse() : Mock.Completion(call.ModelId, "bridged answer");
        });
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request(stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("a/m1", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Contains("bridged answer", text);
        Assert.Contains("[DONE]", text);
        Assert.Equal(2, transport.CallCount);
        Assert.Equal("m1", transport.Calls[0].ModelId);
        Assert.Equal("m1", transport.Calls[1].ModelId);
        Assert.True(transport.Calls[0].Json!["stream"]!.GetValue<bool>());
        Assert.False(transport.Calls[1].Json!["stream"]!.GetValue<bool>());
        Assert.False(host.Router.Runtime.IsCooling("a", "a::m1", out _, out _));
    }

    [Fact]
    public async Task Streaming_EmptyDoneOnly_BridgesToolCallsIntoChunks()
    {
        var config = TwoFreeModels();
        var transport = new FakeTransport(call =>
        {
            if (call.ModelId != "m1") return Mock.Completion(call.ModelId, "fallback");
            var streaming = call.Json?["stream"]?.GetValue<bool>() == true;
            return streaming ? Mock.Sse() : Mock.ToolCall(call.ModelId, "read_file");
        });
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request(stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"tool_calls\"", text);
        Assert.Contains("read_file", text);
        Assert.Contains("Moscow", text);
        Assert.Contains("tool_calls", text);
        Assert.Contains("[DONE]", text);
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task Streaming_EmptyDoneOnly_NonStreamFailureFallsBack()
    {
        var config = TwoFreeModels();
        var transport = new FakeTransport(call =>
        {
            if (call.ModelId != "m1")
                return Mock.Sse("{\"choices\":[{\"delta\":{\"content\":\"second\"}}]}");
            var streaming = call.Json?["stream"]?.GetValue<bool>() == true;
            return streaming ? Mock.Sse() : Mock.Error(503, "down");
        });
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request(stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("b/m2", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Contains("second", text);
        Assert.Equal(3, transport.CallCount);
        Assert.Equal(("a", "m1"), (transport.Calls[0].Connection.Id, transport.Calls[0].ModelId));
        Assert.Equal(("a", "m1"), (transport.Calls[1].Connection.Id, transport.Calls[1].ModelId));
        Assert.Equal(("b", "m2"), (transport.Calls[2].Connection.Id, transport.Calls[2].ModelId));
        Assert.True(host.Router.Runtime.IsCooling("a", "a::m1", out _, out _));
    }

    [Fact]
    public async Task AccountWideFreeLimit_SkipsRestOfDeadAccountWithinSameRequest()
    {
        // Chain: "shared" on all accounts, then "second" on all accounts.
        // acc1 hits an account-wide free limit on "shared": the rest of acc1
        // ("second") must be skipped in the same request, not attempted.
        var config = B.Config(Modes.ZeroCost,
                B.Conn("acc1", "shared", "second"), B.Conn("acc2", "shared", "second"))
            .Model("acc1", "shared", free: true, priority: 900)
            .Model("acc2", "shared", free: true, priority: 800)
            .Model("acc1", "second", free: true, priority: 700)
            .Model("acc2", "second", free: true, priority: 600);
        config.FallbackChain = new List<string> { "shared", "second" };

        var transport = new FakeTransport(call =>
        {
            if (call.Connection.Id == "acc1")
                return Mock.Error(429, "Free usage limit reached.");
            if (call.ModelId == "shared")
                return Mock.Error(503, "down");
            return Mock.Completion(call.ModelId);
        });
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("acc2/second", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Equal(3, transport.CallCount);
        Assert.Equal(("acc1", "shared"), (transport.Calls[0].Connection.Id, transport.Calls[0].ModelId));
        Assert.Equal(("acc2", "shared"), (transport.Calls[1].Connection.Id, transport.Calls[1].ModelId));
        Assert.Equal(("acc2", "second"), (transport.Calls[2].Connection.Id, transport.Calls[2].ModelId));
        // The whole acc1 connection is cooling, even models never tried on it.
        Assert.True(host.Router.Runtime.IsCooling("acc1", "acc1::second", out _, out _));
    }

    [Fact]
    public async Task OpenRouterDailyFreeLimit_CoolsFreeVariantsButKeepsExemptRouteUsable()
    {
        // OpenRouter's "free-models-per-day" 429 is an account-wide quota for ":free"
        // variants, but its `openrouter/free` auto-router is exempt. The router must cool
        // the free variants (for the whole daily window, not 60s) while still using the
        // exempt route on the same account.
        var config = B.Config(Modes.ZeroCost,
                B.Conn("or1", "model-a:free", "model-b:free", "openrouter/free"),
                B.Conn("or2", "openrouter/free"))
            .Model("or1", "model-a:free", free: true, priority: 900)
            .Model("or1", "model-b:free", free: true, priority: 800)
            .Model("or1", "openrouter/free", free: true, priority: 700)
            .Model("or2", "openrouter/free", free: true, priority: 600);
        config.FallbackChain = new List<string> { "model-a:free", "model-b:free", "openrouter/free" };

        var transport = new FakeTransport(call => call.ModelId.EndsWith(":free")
            ? Mock.Error(429,
                "Rate limit exceeded: free-models-per-day. Add 10 credits to unlock 1000 free model requests per day.")
            : Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("or1/openrouter/free", response.Headers.GetValues("x-lightrouter-model").Single());
        // model-a:free failed, model-b:free was skipped (same exhausted free quota),
        // openrouter/free succeeded on the very same account.
        Assert.Equal(2, transport.CallCount);
        Assert.Equal(("or1", "model-a:free"), (transport.Calls[0].Connection.Id, transport.Calls[0].ModelId));
        Assert.Equal(("or1", "openrouter/free"), (transport.Calls[1].Connection.Id, transport.Calls[1].ModelId));

        // Free variants are cooling for the daily window (600s in this config), well above
        // the 60s default; the exempt route on the same connection is not cooling.
        Assert.True(host.Router.Runtime.IsCooling("or1", "or1::model-b:free", out var remaining, out var reason));
        Assert.InRange(remaining.TotalSeconds, 590, 601);
        Assert.Contains("free-models-per-day", reason!);
        Assert.False(host.Router.Runtime.IsCooling("or1", "or1::openrouter/free", out _, out _));

        // The next request skips both cooled free variants and goes straight to the
        // exempt route, still without touching or2.
        var second = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("or1/openrouter/free", second.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Equal(3, transport.CallCount);
        Assert.Equal(("or1", "openrouter/free"), (transport.Calls[2].Connection.Id, transport.Calls[2].ModelId));
    }

    [Fact]
    public async Task DailyFreeQuota_CoolsFreeVariantsAcrossConnectionsSharingAnEndpoint()
    {
        // OpenRouter enforces the free-model daily cap globally across keys/accounts.
        // After one connection reports it, the router must not waste an attempt probing
        // another connection's free variant against the same endpoint.
        var config = B.Config(Modes.ZeroCost,
                B.Conn("or1", "a:free"), B.Conn("or2", "b:free"))
            .Model("or1", "a:free", free: true, priority: 900)
            .Model("or2", "b:free", free: true, priority: 800);
        config.FallbackChain = new List<string> { "a:free", "b:free" };

        var transport = new FakeTransport(_ =>
            Mock.Error(429, "Rate limit exceeded: free-models-per-day. Add 10 credits to unlock free model requests per day."));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Single(transport.Calls);
        Assert.Equal(("or1", "a:free"), (transport.Calls[0].Connection.Id, transport.Calls[0].ModelId));
        // The second connection shares the endpoint, so its free quota is cooling too.
        Assert.True(host.Router.Runtime.IsCooling("or2", "or2::b:free", out _, out _));
    }

    [Fact]
    public async Task AllMatchingModelsCooling_ReturnsDecodedLimit429WithoutUpstreamCall()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"))
            .Model("a", "m1", free: true);
        var transport = new FakeTransport(_ => Mock.Error(429, "Free usage limit reached."));
        await using var host = await TestHost.StartAsync(config, transport);

        var first = await host.ChatAsync(Request());
        var firstJson = await TestHost.ReadJsonAsync(first);
        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal("limit_exceeded", firstJson["error"]!["code"]!.GetValue<string>());
        var firstMessage = firstJson["error"]!["message"]!.GetValue<string>();
        Assert.Contains("LightRouter проверил все выбранные модели и подключения", firstMessage);
        Assert.Contains("попыток к провайдерам: 1", firstMessage);
        Assert.Single(transport.Calls);

        var second = await host.ChatAsync(Request());
        var secondJson = await TestHost.ReadJsonAsync(second);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal("limit_exceeded", secondJson["error"]!["code"]!.GetValue<string>());
        var message = secondJson["error"]!["message"]!.GetValue<string>();
        Assert.Contains("Лимит исчерпан", message);
        Assert.Contains("LightRouter проверил все выбранные модели на всех подключениях", message);
        Assert.Contains("(проверено вариантов: 1, подключений: 1)", message);
        // The API caller must never see the upstream provider's text.
        Assert.DoesNotContain("Free usage limit reached", message);
        Assert.DoesNotContain("opencode.ai", message);
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task ExhaustedAttempts_ReturnRouterOwnedErrorWithoutProviderText()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true, priority: 300)
            .Model("b", "m2", free: true, priority: 200)
            .MaxAttempts(2);
        var transport = new FakeTransport(_ => Mock.Error(503, "provider secret: upstream exploded"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());
        var json = await TestHost.ReadJsonAsync(response);
        var message = json["error"]!["message"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("server_error", json["error"]!["code"]!.GetValue<string>());
        Assert.Contains("Сервер недоступен", message);
        Assert.Contains("LightRouter проверил все выбранные модели и подключения", message);
        Assert.Contains("(вариантов: 2, попыток к провайдерам: 2, пропущено по кулдауну: 0)", message);
        Assert.DoesNotContain("provider secret", message);
        Assert.DoesNotContain("upstream exploded", message);
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task AllCoolingWithMixedReasons_ReportsLimitCodeAndAuditCountsWithoutProviderText()
    {
        // m1 cooled by a 503, m2 by an account free-usage limit. The all-cooling answer
        // must be classified by the dominant (limit) reason, state how many selected
        // variants/connections were audited, and leak neither provider text.
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true, priority: 300)
            .Model("b", "m2", free: true, priority: 200);
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Error(503, "provider exploded")
            : Mock.Error(429, "Free usage limit reached."));
        await using var host = await TestHost.StartAsync(config, transport);

        var first = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal(2, transport.CallCount);

        var second = await host.ChatAsync(Request());
        var json = await TestHost.ReadJsonAsync(second);
        var message = json["error"]!["message"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal("limit_exceeded", json["error"]!["code"]!.GetValue<string>());
        Assert.Contains("LightRouter проверил все выбранные модели на всех подключениях", message);
        Assert.Contains("(проверено вариантов: 2, подключений: 2)", message);
        Assert.DoesNotContain("provider exploded", message);
        Assert.DoesNotContain("Free usage limit reached", message);
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task TimeoutOnOneModel_CoolsOnlyThatModelAndTriesSiblingOnSameAccount()
    {
        // A slow/hung model must not put its whole connection on cooldown: the sibling
        // model on the same account still has to be attempted in this very request.
        var config = B.Config(Modes.ZeroCost, B.Conn("acc1", "slow", "fast"))
            .Model("acc1", "slow", free: true, priority: 900)
            .Model("acc1", "fast", free: true, priority: 800);
        config.FallbackChain = new List<string> { "slow", "fast" };
        config.Routing.RequestTimeoutSeconds = 1;

        var transport = new FakeTransport(async (call, ct) =>
        {
            if (call.ModelId == "slow")
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return Mock.Completion(call.ModelId);
            }
            return Mock.Completion(call.ModelId);
        });
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("acc1/fast", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.Equal(2, transport.CallCount);
        Assert.Equal(("acc1", "slow"), (transport.Calls[0].Connection.Id, transport.Calls[0].ModelId));
        Assert.Equal(("acc1", "fast"), (transport.Calls[1].Connection.Id, transport.Calls[1].ModelId));
        Assert.True(host.Router.Runtime.IsCooling("acc1", "acc1::slow", out _, out var reason));
        Assert.Contains("timeout", reason!);
        Assert.False(host.Router.Runtime.IsCooling("acc1", "acc1::fast", out _, out _));
    }

    [Fact]
    public async Task ChainAudit_ExplainsDisabledConnectionsAndMissingModels()
    {
        var disabled = B.Conn("off", "m2");
        disabled.Enabled = false;
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), disabled)
            .Model("a", "m1", free: true, priority: 300);
        config.FallbackChain = new List<string> { "m1", "m2", "ghost" };
        var transport = new FakeTransport(_ => Mock.Error(429, "Free usage limit reached."));
        await using var host = await TestHost.StartAsync(config, transport);

        var first = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);

        var second = await host.ChatAsync(Request());
        var json = await TestHost.ReadJsonAsync(second);
        var message = json["error"]!["message"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Contains("Chain audit", message);
        Assert.Contains("m2", message);
        Assert.Contains("only on disabled connections", message);
        Assert.Contains("ghost", message);
        Assert.Contains("not in any provider catalog", message);
        Assert.Contains("m1 (cooling down", message);
        Assert.Single(transport.Calls);
    }

    private sealed class FailingStream : Stream
    {
        private static readonly byte[] First =
            Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"first\"}}]}\n\n");

        private bool _sentFirst;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("stream exploded");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                First.CopyTo(buffer);
                return new ValueTask<int>(First.Length);
            }
            throw new IOException("stream exploded after first fragment");
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
