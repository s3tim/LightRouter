using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightRouter.Configuration;
using LightRouter.Security;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LightRouter.Tests;

public class ApiTests
{
    private static object Request(string model = "auto", bool stream = false) => new
    {
        model,
        stream,
        messages = new[] { new { role = "user", content = "hello" } },
        max_tokens = 64
    };

    private static RouterConfig FreeConfig() =>
        B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("b", "m2"))
            .Model("a", "m1", free: true, priority: 300)
            .Model("b", "m2", free: true, priority: 100);

    [Fact]
    public async Task ClientAndAdminEndpointsRequireTheirOwnTokens()
    {
        var config = FreeConfig();
        config.Server.RequireAdminPassword = true;
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));

        using var anon = new HttpClient { BaseAddress = new Uri(host.BaseUrl + "/") };

        var models = await anon.GetAsync("v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, models.StatusCode);

        var admin = await anon.GetAsync("admin/config");
        Assert.Equal(HttpStatusCode.Unauthorized, admin.StatusCode);

        var health = await anon.GetAsync("health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // A valid client key must not open admin endpoints.
        var clientOnly = await host.Client.GetAsync("admin/config");
        Assert.Equal(HttpStatusCode.Unauthorized, clientOnly.StatusCode);

        var adminOk = await host.AdminAsync(HttpMethod.Get, "admin/config");
        Assert.Equal(HttpStatusCode.OK, adminOk.StatusCode);
    }

    [Fact]
    public async Task ModelsEndpoint_ListsOnlyModelsUsableInCurrentMode()
    {
        var config = B.Config(Modes.ZeroCost, B.Conn("a", "m1"), B.Conn("p", "paid"))
            .Model("a", "m1", free: true)
            .Model("p", "paid", free: false, inCost: 5, outCost: 5);
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));

        var body = await TestHost.ReadJsonAsync(await host.Client.GetAsync("v1/models"));
        var ids = body["data"]!.AsArray().Select(x => x!["id"]!.GetValue<string>()).ToArray();

        Assert.Contains("auto", ids);
        Assert.Contains("a/m1", ids);
        Assert.DoesNotContain("p/paid", ids);

        var missing = await host.Client.GetAsync("v1/models/p/paid");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Streaming_RelaysSseAndKeepsToolMetadata()
    {
        var config = FreeConfig();
        var transport = new FakeTransport(_ => Mock.Sse(
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"}}]}",
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"},\"finish_reason\":\"stop\"}]}"));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request(stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("text/event-stream", response.Content.Headers.ContentType!.ToString());
        Assert.Contains("\"content\":\"Hello\"", text);
        Assert.Contains("[DONE]", text);
        Assert.Equal("a/m1", response.Headers.GetValues("x-lightrouter-model").Single());
        Assert.True(transport.Calls[0].Json!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ToolCallingRequestAndResponsePassThrough()
    {
        var config = FreeConfig();
        var transport = new FakeTransport(_ => Mock.ToolCall("m1"));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(new
        {
            model = "auto",
            messages = new[] { new { role = "user", content = "weather in Moscow?" } },
            tools = new object[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = "get_weather",
                        description = "Get the weather",
                        parameters = new { type = "object", properties = new { city = new { type = "string" } } }
                    }
                }
            },
            tool_choice = "auto"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await TestHost.ReadJsonAsync(response);
        Assert.Equal("get_weather",
            json["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>());

        var upstream = transport.Calls[0].Json!;
        Assert.Equal("get_weather", upstream["tools"]![0]!["function"]!["name"]!.GetValue<string>());
        Assert.Equal("auto", upstream["tool_choice"]!.GetValue<string>());
    }

    [Fact]
    public async Task JsonModeAndModelParametersAreForwarded()
    {
        var config = FreeConfig();
        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.ChatAsync(new
        {
            model = "auto",
            messages = new[] { new { role = "system", content = "Answer as JSON" }, new { role = "user", content = "give json" } },
            response_format = new { type = "json_object" },
            temperature = 0.3,
            top_p = 0.9,
            max_tokens = 128
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var upstream = transport.Calls[0].Json!;
        Assert.Equal("json_object", upstream["response_format"]!["type"]!.GetValue<string>());
        Assert.Equal(0.3, upstream["temperature"]!.GetValue<double>(), 3);
        Assert.Equal(0.9, upstream["top_p"]!.GetValue<double>(), 3);
        Assert.Equal(128, upstream["max_tokens"]!.GetValue<int>());
        Assert.Equal("system", upstream["messages"]![0]!["role"]!.GetValue<string>());
    }

    [Fact]
    public async Task ShutdownEndpointRequestsFullShutdown()
    {
        var config = FreeConfig();
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));
        var state = host.Router.App.Services.GetRequiredService<RouterState>();

        var response = await host.AdminAsync(HttpMethod.Post, "/admin/shutdown", new { });
        var json = await TestHost.ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(json["ok"]!.GetValue<bool>());
        Assert.True(json["shuttingDown"]!.GetValue<bool>());

        // The stop itself is deferred so the response can reach the caller first;
        // in tray mode it exits the WinForms loop, in console mode it ends WaitForShutdown.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!state.IsShutdownRequested && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.True(state.IsShutdownRequested);
        // One-time: a second request must not re-fire the shutdown event.
        Assert.False(state.RequestShutdown());
    }

    [Fact]
    public async Task TerminalProviderErrorIsTranslatedWithoutFallback()
    {
        var config = FreeConfig();
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Error(400, "bad temperature")
            : Mock.Completion("m2"));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request());
        var json = await TestHost.ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_request", json["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("bad temperature", json["error"]!["message"]!.GetValue<string>());
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task ProbeAll_VisitsEveryRequestedRouteAndRejectsInvalidSuccess()
    {
        var config = FreeConfig();
        var transport = new FakeTransport(call => call.ModelId == "m1"
            ? Mock.Json("{\"error\":\"not a completion\"}") : Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var response = await host.AdminAsync(HttpMethod.Post, "admin/models/probe-all",
            new { keys = new[] { "a::m1", "b::m2" } });
        var json = await TestHost.ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, json["total"]!.GetValue<int>());
        Assert.Equal(1, json["okCount"]!.GetValue<int>());
        Assert.Equal("invalid_response", json["results"]![0]!["code"]!.GetValue<string>());
        Assert.True(json["results"]![1]!["ok"]!.GetValue<bool>());
        Assert.Equal(2, transport.CallCount);
    }

    [Fact]
    public async Task ConfigHotReload_ChangesRoutingWithoutRestart()
    {
        var config = FreeConfig();
        var transport = new FakeTransport(call => Mock.Completion(call.ModelId));
        await using var host = await TestHost.StartAsync(config, transport);

        var first = await host.ChatAsync(Request());
        Assert.Equal("a/m1", first.Headers.GetValues("x-lightrouter-model").Single());

        var doc = await host.AdminJsonAsync("admin/config");
        var configNode = doc["config"]!.DeepClone().AsObject();
        configNode["profiles"]![0]!["allowed"] = new JsonArray(
            new JsonObject { ["connection"] = "b", ["model"] = "m2" });

        var save = await host.AdminAsync(HttpMethod.Post, "admin/config", configNode);
        var saveBody = await save.Content.ReadAsStringAsync();
        Assert.True(save.IsSuccessStatusCode, saveBody);

        var second = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("b/m2", second.Headers.GetValues("x-lightrouter-model").Single());
    }

    [Fact]
    public async Task InvalidConfigIsRejectedAndPreviousConfigStaysActive()
    {
        var config = FreeConfig();
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));

        var doc = await host.AdminJsonAsync("admin/config");
        var configNode = doc["config"]!.DeepClone().AsObject();
        configNode["profiles"] = new JsonArray();

        var save = await host.AdminAsync(HttpMethod.Post, "admin/config", configNode);
        Assert.Equal(HttpStatusCode.BadRequest, save.StatusCode);

        var current = await host.AdminJsonAsync("admin/config");
        Assert.Single(current["config"]!["profiles"]!.AsArray());
        Assert.Equal(Modes.ZeroCost, current["config"]!["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task ModeChangeAndRollbackWorkWithoutRestart()
    {
        await using var host = await TestHost.StartAsync(FreeConfig(), new FakeTransport(_ => Mock.Completion("m1")));

        var change = await host.AdminAsync(HttpMethod.Post, "admin/mode", new { mode = Modes.Balanced });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);

        var afterChange = await host.AdminJsonAsync("admin/config");
        Assert.Equal(Modes.Balanced, afterChange["config"]!["mode"]!.GetValue<string>());

        var rollback = await host.AdminAsync(HttpMethod.Post, "admin/rollback", new { });
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);

        var afterRollback = await host.AdminJsonAsync("admin/config");
        Assert.Equal(Modes.ZeroCost, afterRollback["config"]!["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task UsageIsAccountedInStatsAndHeaders()
    {
        var config = B.Config(Modes.Balanced, B.Conn("paid", "pro"))
            .Model("paid", "pro", free: false, inCost: 100, outCost: 200)
            .Profile(p => p.AllowPaid = true);

        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("pro")));
        var response = await host.ChatAsync(Request());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var costHeader = response.Headers.GetValues("x-lightrouter-cost-usd").Single();
        Assert.Equal("0.002", costHeader);

        var stats = await host.AdminJsonAsync("admin/stats");
        Assert.Equal(0.002m, stats["stats"]!["monthSpend"]!.GetValue<decimal>());
        Assert.Equal(1, stats["stats"]!["paidRequests"]!.GetValue<long>());
        Assert.Equal(0, stats["stats"]!["freeRequests"]!.GetValue<long>());
    }

    [Fact]
    public async Task ExportedConfigAndDiskFileContainNoProviderSecrets()
    {
        var config = FreeConfig();
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));

        host.Router.Secrets.Set("connection:a", "sk-super-secret-value");
        var export = await host.AdminAsync(HttpMethod.Get, "admin/export");
        var text = await export.Content.ReadAsStringAsync();

        Assert.DoesNotContain("sk-super-secret-value", text);
        Assert.Contains("connections", text);

        var disk = await File.ReadAllTextAsync(host.Router.Paths.ConfigPath);
        Assert.DoesNotContain("sk-super-secret-value", disk);
        Assert.DoesNotContain(host.AdminPassword, disk);
        Assert.DoesNotContain(host.ClientKey, disk);
    }

    [Fact]
    public async Task OversizedMalformedAndIncompleteRequestsAreRejected()
    {
        var config = FreeConfig();
        config.Server.MaxRequestBytes = 64 * 1024;
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));

        var big = new string('x', 100_000);
        var oversized = await host.ChatAsync(new { model = "auto", messages = new[] { new { role = "user", content = big } } });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);

        var malformed = await host.ChatAsync("{not valid json");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        var noMessages = await host.ChatAsync("{\"model\":\"auto\"}");
        Assert.Equal(HttpStatusCode.BadRequest, noMessages.StatusCode);
    }

    [Fact]
    public async Task ConfigFileEditIsHotReloadedAtomically()
    {
        var config = FreeConfig();
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));

        var edited = host.Router.Store.Current.Clone();
        edited.Mode = Modes.Balanced;
        await File.WriteAllTextAsync(host.Router.Paths.ConfigPath, JsonDefaults.ToJson(edited));

        var result = host.Router.Store.ReloadFromDiskIfChanged();
        Assert.NotNull(result);
        Assert.True(result!.Ok);
        Assert.Equal(Modes.Balanced, host.Router.Store.Current.Mode);

        await File.WriteAllTextAsync(host.Router.Paths.ConfigPath, "{\"profiles\":[]}");
        var broken = host.Router.Store.ReloadFromDiskIfChanged();
        Assert.NotNull(broken);
        Assert.False(broken!.Ok);
        Assert.Equal(Modes.Balanced, host.Router.Store.Current.Mode);
    }

    [Fact]
    public async Task ConfigImportCannotOverwriteLocalTokenHashes()
    {
        await using var host = await TestHost.StartAsync(FreeConfig(), new FakeTransport(_ => Mock.Completion("m1")));

        var doc = await host.AdminJsonAsync("admin/config");
        var cfg = doc["config"]!.DeepClone().AsObject();
        cfg["server"]!["clientKeySha256"] = "deadbeef";
        cfg["server"]!["adminPasswordHash"] = "deadbeef";

        var save = await host.AdminAsync(HttpMethod.Post, "admin/config", cfg);
        Assert.True(save.IsSuccessStatusCode);

        Assert.NotEqual("deadbeef", host.Router.Store.Current.Server.ClientKeySha256);
        Assert.NotEqual("deadbeef", host.Router.Store.Current.Server.AdminPasswordHash);

        // The existing admin token still authenticates.
        var check = await host.AdminAsync(HttpMethod.Get, "admin/config");
        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
    }

    [Fact]
    public async Task AdminPanelIsOpenByDefaultOnLoopback()
    {
        await using var host = await TestHost.StartAsync(FreeConfig(), new FakeTransport(_ => Mock.Completion("m1")));
        using var anon = new HttpClient { BaseAddress = new Uri(host.BaseUrl + "/") };

        var response = await anon.GetAsync("admin/config");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AdminPasswordIsEnforcedOnlyWhenEnabled()
    {
        var config = FreeConfig();
        config.Server.RequireAdminPassword = true;
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));

        using var anon = new HttpClient { BaseAddress = new Uri(host.BaseUrl + "/") };
        var without = await anon.GetAsync("admin/config");
        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "admin/config");
        request.Headers.Add("X-Admin-Password", host.AdminPassword);
        var withPassword = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, withPassword.StatusCode);
    }

    [Fact]
    public async Task AdminStatsIncludeProfileAndConnectionState()
    {
        var config = FreeConfig();
        await using var host = await TestHost.StartAsync(config, new FakeTransport(_ => Mock.Completion("m1")));
        await host.ChatAsync(Request());

        var stats = await host.AdminJsonAsync("admin/stats");
        Assert.Equal("test", stats["activeProfile"]!.GetValue<string>());
        Assert.Equal(Modes.ZeroCost, stats["effectiveMode"]!.GetValue<string>());
        Assert.Equal(1, stats["stats"]!["totalRequests"]!.GetValue<long>());
        Assert.Equal(1, stats["stats"]!["freeRequests"]!.GetValue<long>());
        var connections = stats["connections"]!.AsArray();
        Assert.Equal(2, connections.Count);
        Assert.Contains(connections, c => c!["id"]!.GetValue<string>() == "a" &&
                                          c!["requests"]!.GetValue<long>() == 1);
    }

    [Fact]
    public async Task ClientKeys_CreateAddDeleteLifecycle()
    {
        await using var host = await TestHost.StartAsync(FreeConfig(), new FakeTransport(_ => Mock.Completion("m1")));

        // Initially there is exactly one (primary) key.
        var initial = await host.AdminJsonAsync("admin/client-keys");
        var initialKeys = initial["keys"]!.AsArray();
        Assert.Single(initialKeys);
        Assert.True(initialKeys[0]!["primary"]!.GetValue<bool>());
        var primaryHash = initialKeys[0]!["hash"]!.GetValue<string>();

        // Create a generated key: shown once, authenticates, primary still works.
        var createdResponse = await host.AdminAsync(HttpMethod.Post, "admin/client-keys", new { label = "generated" });
        var created = await TestHost.ReadJsonAsync(createdResponse);
        Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
        var generatedKey = created["key"]!.GetValue<string>();
        Assert.StartsWith("lr-", generatedKey);
        var generatedHash = created["hash"]!.GetValue<string>();

        using var generatedClient = new HttpClient { BaseAddress = new Uri(host.BaseUrl + "/") };
        generatedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", generatedKey);
        Assert.Equal(HttpStatusCode.OK, (await generatedClient.GetAsync("v1/models")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("v1/models")).StatusCode);

        // Add a custom key manually; duplicates are rejected.
        const string customKey = "lr-custom-test-key-12345";
        var add = await host.AdminAsync(HttpMethod.Post, "admin/client-keys/add", new { key = customKey, label = "manual" });
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);
        var duplicate = await host.AdminAsync(HttpMethod.Post, "admin/client-keys/add", new { key = customKey });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        using var customClient = new HttpClient { BaseAddress = new Uri(host.BaseUrl + "/") };
        customClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customKey);
        Assert.Equal(HttpStatusCode.OK, (await customClient.GetAsync("v1/models")).StatusCode);

        // The primary key cannot be deleted.
        var deletePrimary = await host.AdminAsync(HttpMethod.Delete, $"admin/client-keys/{primaryHash}");
        Assert.Equal(HttpStatusCode.Conflict, deletePrimary.StatusCode);

        // Deleting a secondary key revokes it immediately; the primary keeps working.
        var customHash = (await host.AdminJsonAsync("admin/client-keys"))["keys"]!.AsArray()
            .Select(x => x!).Single(x => x["label"]?.GetValue<string>() == "manual")["hash"]!.GetValue<string>();
        var deleteCustom = await host.AdminAsync(HttpMethod.Delete, $"admin/client-keys/{customHash}");
        Assert.Equal(HttpStatusCode.OK, deleteCustom.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await customClient.GetAsync("v1/models")).StatusCode);

        var deleteGenerated = await host.AdminAsync(HttpMethod.Delete, $"admin/client-keys/{generatedHash}");
        Assert.Equal(HttpStatusCode.OK, deleteGenerated.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await generatedClient.GetAsync("v1/models")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("v1/models")).StatusCode);

        // Plaintext keys never land in the config file on disk.
        var disk = await File.ReadAllTextAsync(host.Router.Paths.ConfigPath);
        Assert.DoesNotContain(generatedKey, disk);
        Assert.DoesNotContain(customKey, disk);
    }
}
