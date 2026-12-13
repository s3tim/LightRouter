using System.Net;
using System.Text.Json.Nodes;
using LightRouter.Configuration;
using Xunit;

namespace LightRouter.Tests;

public class RoutingTests
{
    private static object Request(string model = "auto", string content = "hello", int maxTokens = 64) => new
    {
        model,
        messages = new[] { new { role = "user", content } },
        max_tokens = maxTokens
    };

    private static void AssertModel(HttpResponseMessage response, string expected)
    {
        Assert.True(response.Headers.TryGetValues("x-lightrouter-model", out var values),
            "x-lightrouter-model header is missing");
        Assert.Equal(expected, values!.Single());
    }

    [Fact]
    public async Task ZeroCost_ChoosesFreeModel_EvenWhenPaidModelHasHigherPriority()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("free", "fast"), B.Conn("paid", "pro"))
            .Model("free", "fast", free: true, priority: 1)
            .Model("paid", "pro", free: false, inCost: 50, outCost: 50, priority: 900);

        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "free/fast");
        Assert.Single(transport.Calls);
        Assert.Equal("fast", transport.Calls[0].ModelId);
    }

    [Fact]
    public async Task ZeroCost_BlocksPaidModel_WhenNoFreeModelIsAvailable()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("paid", "pro"))
            .Model("paid", "pro", free: false, inCost: 10, outCost: 20)
            .Profile(p => p.AllowPaid = true);

        var transport = new FakeTransport(_ => Mock.Completion("pro"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());
        var json = await TestHost.ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal("cost_firewall", json["error"]!["code"]!.GetValue<string>());
        Assert.Equal("insufficient_quota", json["error"]!["type"]!.GetValue<string>());
        Assert.Contains("ZERO COST", json["error"]!["message"]!.GetValue<string>());
        Assert.Empty(transport.Calls);
    }

    [Fact]
    public async Task ZeroCost_BlocksPaidModel_EvenWhenExplicitlyRequestedAndPaidAllowed()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("paid", "pro"))
            .Model("paid", "pro", free: false, inCost: 10, outCost: 20)
            .Profile(p => p.AllowPaid = true);

        var transport = new FakeTransport(_ => Mock.Completion("pro"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request("paid/pro"));

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Empty(transport.Calls);
    }

    [Fact]
    public async Task ZeroCost_BlocksUnknownPricedModel()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("mystery", "m1"))
            .Model("mystery", "m1", free: null, inCost: null, outCost: null)
            .Profile(p => p.AllowPaid = true);

        var transport = new FakeTransport(_ => Mock.Completion("m1"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());
        var json = await TestHost.ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains("price unknown", json["error"]!["message"]!.GetValue<string>());
        Assert.Empty(transport.Calls);
    }

    [Fact]
    public async Task PrefixedAutoModelIsTreatedAsAuto()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"))
            .Model("a", "m1", free: true);
        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request("lightrouter/auto"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "a/m1");
    }

    [Fact]
    public async Task Routing_NeverUsesModelOutsideProfilePool()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true)
            .Model("b", "m2", free: true)
            .Profile(p => p.Allowed = new List<ModelGrant> { new() { Connection = "a", Model = "m1" } });

        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var first = await host.ChatAsync(Request());
        AssertModel(first, "a/m1");

        var blocked = await host.ChatAsync(Request("b/m2"));
        var json = await TestHost.ReadJsonAsync(blocked);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal("model_not_in_pool", json["error"]!["code"]!.GetValue<string>());
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task Routing_FiltersByToolCallingSupport()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "no-tools"), B.Conn("b", "tools-ok"))
            .Model("a", "no-tools", free: true, tools: false)
            .Model("b", "tools-ok", free: true, tools: true);

        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(new
        {
            model = "auto",
            messages = new[] { new { role = "user", content = "what is the weather?" } },
            tools = new[]
            {
                new
                {
                    type = "function",
                    function = new { name = "get_weather", description = "weather", parameters = new { type = "object" } }
                }
            }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "b/tools-ok");
        Assert.Single(transport.Calls);
        Assert.NotNull(transport.Calls[0].Json!["tools"]);
    }

    [Fact]
    public async Task Routing_FiltersByVisionSupport()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "text-only"), B.Conn("b", "vision"))
            .Model("a", "text-only", free: true, vision: false)
            .Model("b", "vision", free: true, vision: true);

        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(new
        {
            model = "auto",
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = "what is on this picture?" },
                        new { type = "image_url", image_url = new { url = "data:image/png;base64,AAAA" } }
                    }
                }
            }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "b/vision");
    }

    [Fact]
    public async Task Routing_UsesHigherManualPriorityWhenOtherwiseEqual()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true, priority: 10)
            .Model("b", "m2", free: true, priority: 500);

        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());
        AssertModel(response, "b/m2");
    }

    [Fact]
    public async Task ManualMode_UsesOnlyPinnedModels()
    {
        var config = B.Config(Modes.Manual, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true)
            .Model("b", "m2", free: true)
            .Profile(p => p.ManualModels = new List<string> { "a/m1" });

        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var auto = await host.ChatAsync(Request());
        AssertModel(auto, "a/m1");

        var pinnedOnly = await host.ChatAsync(Request("b/m2"));
        Assert.Equal(HttpStatusCode.Forbidden, pinnedOnly.StatusCode);
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task FreeFirst_FallsBackToPaidOnlyWhenProfileAllowsIt()
    {
        var config = B.Config(Modes.FreeFirst, B.Conn("free", "m1"), B.Conn("paid", "m2"))
            .Model("free", "m1", free: true, priority: 200)
            .Model("paid", "m2", free: false, inCost: 1, outCost: 1)
            .Profile(p => p.AllowPaid = true);

        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Error(503, "temporarily unavailable")
            : Mock.Completion("m2"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "paid/m2");
        Assert.Equal(2, transport.CallCount);
        Assert.Equal("m1", transport.Calls[0].ModelId);
        Assert.Equal("m2", transport.Calls[1].ModelId);
    }

    [Fact]
    public async Task ZeroCost_DoesNotFallBackToPaidAfterFreeFailure()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("free", "m1"), B.Conn("paid", "m2"))
            .Model("free", "m1", free: true)
            .Model("paid", "m2", free: false, inCost: 1, outCost: 1)
            .Profile(p => p.AllowPaid = true);

        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Error(503, "down")
            : Mock.Completion("m2"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Single(transport.Calls);
        Assert.Equal("m1", transport.Calls[0].ModelId);
    }

    [Fact]
    public async Task Balanced_BlocksPaidRequestOverRemainingBudget()
    {
        var config = B.Config(Modes.Balanced, B.Conn("paid", "expensive"))
            .Model("paid", "expensive", free: false, inCost: 1000, outCost: 1000)
            .Profile(p => p.AllowPaid = true);
        config.Budget.MonthlyLimitUsd = 0.001m;
        config.Budget.Enforce = true;

        var transport = new FakeTransport(_ => Mock.Completion("expensive"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());
        var json = await TestHost.ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains("budget", json["error"]!["message"]!.GetValue<string>());
        Assert.Empty(transport.Calls);
    }

    [Fact]
    public async Task GlobalEnabledModelsListIsHardFilter()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true, priority: 100)
            .Model("b", "m2", free: true, priority: 900);
        config.EnabledModels = new List<string> { "a::m1" };

        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "a/m1");
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task LocalRateLimit_ExcludesConnectionAfterLimit()
    {
        var now = new FakeTimeProvider();
        var conn = B.Conn("a", "m1");
        conn.Limits.RequestsPerMinute = 1;
        var config = B.Config(Modes.ZeroCost, conn).Model("a", "m1", free: true);

        var transport = new FakeTransport(_ => Mock.Completion("m1"));
        await using var host = await TestHost.StartAsync(config, transport, now);

        var first = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        Assert.Single(transport.Calls);

        now.Advance(TimeSpan.FromMinutes(1.1));
        var third = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task FallbackChain_TriesModelOnAllAccountsBeforeNextModel()
    {
        // Same model "shared" exists on two accounts; "second" exists only on acc1.
        // Chain order must win over scoring/priority and over MaxAttempts=1.
        // The 429 here is a per-model rate limit ("rate limited"), not an account-wide
        // free-usage limit — that case cools the whole account (see FallbackTests).
        var config = B.Config(Modes.ZeroCost, B.Conn("acc1", "shared", "second"), B.Conn("acc2", "shared"))
            .Model("acc1", "shared", free: true, priority: 1)
            .Model("acc2", "shared", free: true, priority: 2)
            .Model("acc1", "second", free: true, priority: 900)
            .MaxAttempts(1);
        config.FallbackChain = new List<string> { "shared", "second" };

        var transport = new FakeTransport(call => call.ModelId == "shared"
            ? Mock.Error(429, "rate limited")
            : Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "acc1/second");
        Assert.Equal(3, transport.CallCount);
        Assert.Equal("shared", transport.Calls[0].ModelId);
        Assert.Equal("shared", transport.Calls[1].ModelId);
        Assert.NotEqual(transport.Calls[0].Connection.Id, transport.Calls[1].Connection.Id);
        Assert.Equal("second", transport.Calls[2].ModelId);
    }

    [Fact]
    public async Task FallbackChain_FirstWorkingAccountWins()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("acc1", "shared", "second"), B.Conn("acc2", "shared"))
            .Model("acc1", "shared", free: true, priority: 900)
            .Model("acc2", "shared", free: true, priority: 1)
            .Model("acc1", "second", free: true, priority: 500);
        config.FallbackChain = new List<string> { "shared", "second" };

        var transport = new FakeTransport(call => call.Connection.Id == "acc1" && call.ModelId == "shared"
            ? Mock.Error(402, "balance is empty")
            : Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "acc2/shared");
        Assert.Equal(2, transport.CallCount);
        Assert.Equal("shared", transport.Calls[1].ModelId);
        Assert.Equal("acc2", transport.Calls[1].Connection.Id);
    }

    [Fact]
    public async Task FallbackChain_PinnedEntryTriesOnlyPinnedAccountAtThatPosition()
    {
        // "acc2::shared" pins chain position 1 to acc2 only: even though acc1/shared has
        // the higher priority, it must not be tried at that position at all.
        var config = B.Config(Modes.ZeroCost, B.Conn("acc1", "shared", "second"), B.Conn("acc2", "shared"))
            .Model("acc1", "shared", free: true, priority: 900)
            .Model("acc2", "shared", free: true, priority: 800)
            .Model("acc1", "second", free: true, priority: 700)
            .MaxAttempts(1);
        config.FallbackChain = new List<string> { "acc2::shared", "second" };

        var transport = new FakeTransport(call => call.Connection.Id == "acc2" && call.ModelId == "shared"
            ? Mock.Error(503, "down")
            : Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "acc1/second");
        Assert.Equal(2, transport.CallCount);
        Assert.Equal(("acc2", "shared"), (transport.Calls[0].Connection.Id, transport.Calls[0].ModelId));
        Assert.Equal(("acc1", "second"), (transport.Calls[1].Connection.Id, transport.Calls[1].ModelId));
    }

    [Fact]
    public async Task FallbackChain_VisitsEveryAccountEvenBeyondOneHundredCandidates()
    {
        var connections = Enumerable.Range(0, 101).Select(i => B.Conn($"account{i}", "shared")).ToArray();
        var config = B.Config(Modes.ZeroCost, connections).MaxAttempts(1);
        config.FallbackChain = new List<string> { "shared" };
        foreach (var conn in connections) config.Model(conn.Id, "shared", free: true);

        var transport = new FakeTransport(call => call.Connection.Id == "account99"
            ? Mock.Completion(call.ModelId) : Mock.Error(429, "rate limited"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertModel(response, "account99/shared");
        Assert.Equal(101, transport.CallCount);
    }
}
