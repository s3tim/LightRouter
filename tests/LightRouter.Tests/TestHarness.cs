using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightRouter.Configuration;
using LightRouter.Hosting;
using LightRouter.Providers;
using Xunit;

namespace LightRouter.Tests;

public sealed record UpstreamCall(ConnectionConfig Connection, HttpMethod Method, string Url, byte[]? Body)
{
    public string ModelId =>
        Body is null ? "" : (JsonNode.Parse(Body)?["model"]?.GetValue<string>() ?? "");
    public JsonNode? Json => Body is null ? null : JsonNode.Parse(Body);
}

public sealed class FakeTransport : IUpstreamTransport
{
    private readonly Func<UpstreamCall, CancellationToken, Task<HttpResponseMessage>> _handler;
    private readonly object _lock = new();
    private readonly List<UpstreamCall> _calls = new();

    public FakeTransport(Func<UpstreamCall, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;

    public FakeTransport(Func<UpstreamCall, HttpResponseMessage> handler)
        : this((call, _) => Task.FromResult(handler(call))) { }

    public IReadOnlyList<UpstreamCall> Calls
    {
        get { lock (_lock) return _calls.ToArray(); }
    }

    public int CallCount => Calls.Count;

    public Task<HttpResponseMessage> SendAsync(ConnectionConfig connection, HttpMethod method, string url, byte[]? body,
        CancellationToken ct)
    {
        var call = new UpstreamCall(connection, method, url, body);
        lock (_lock) _calls.Add(call);
        return _handler(call, ct);
    }
}

public static class Mock
{
    public static HttpResponseMessage Json(string json, int status = 200) => new((HttpStatusCode)status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    public static HttpResponseMessage Completion(string model, string content = "ok", int? promptTokens = 10,
        int? completionTokens = 5, string finishReason = "stop")
    {
        var body = new JsonObject
        {
            ["id"] = "chatcmpl-test",
            ["object"] = "chat.completion",
            ["created"] = 0,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content },
                ["finish_reason"] = finishReason
            })
        };
        if (promptTokens is not null && completionTokens is not null)
            body["usage"] = new JsonObject
            {
                ["prompt_tokens"] = promptTokens.Value,
                ["completion_tokens"] = completionTokens.Value,
                ["total_tokens"] = promptTokens.Value + completionTokens.Value
            };
        return Json(body.ToJsonString());
    }

    public static HttpResponseMessage ToolCall(string model, string toolName = "get_weather")
    {
        var body = new JsonObject
        {
            ["id"] = "chatcmpl-tool",
            ["object"] = "chat.completion",
            ["created"] = 0,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "call_1",
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = toolName, ["arguments"] = "{\"city\":\"Moscow\"}" }
                    })
                },
                ["finish_reason"] = "tool_calls"
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 20, ["completion_tokens"] = 8, ["total_tokens"] = 28 }
        };
        return Json(body.ToJsonString());
    }

    public static HttpResponseMessage Error(int status, string message, int? retryAfterSeconds = null)
    {
        var response = Json(JsonSerializer.Serialize(new { error = new { message } }), status);
        if (retryAfterSeconds is int seconds)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    public static HttpResponseMessage Sse(params string[] chunks)
    {
        var sb = new StringBuilder();
        foreach (var chunk in chunks)
            sb.Append("data: ").Append(chunk).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        var content = new StringContent(sb.ToString(), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    public static HttpResponseMessage Stream(HttpContent content) =>
        new(HttpStatusCode.OK) { Content = content };
}

public static class B
{
    public static ConnectionConfig Conn(string id, params string[] models) => new()
    {
        Id = id,
        Name = id,
        Provider = "mock",
        BaseUrl = "https://mock.local/v1",
        AuthType = "none",
        AllowedModels = models.ToList(),
        Priority = 100
    };

    public static RouterConfig Config(string mode, params ConnectionConfig[] connections)
    {
        var conns = connections.ToList();
        var profile = new ProfileConfig
        {
            Id = "test",
            Name = "Test profile",
            Allowed = conns.SelectMany(c => c.AllowedModels.Select(m => new ModelGrant
            {
                Connection = c.Id,
                Model = m
            })).ToList()
        };

        return new RouterConfig
        {
            Mode = mode,
            ActiveProfile = profile.Id,
            Profiles = new List<ProfileConfig> { profile },
            Connections = conns,
            Routing = new RoutingConfig
            {
                MaxAttempts = 3,
                RequestTimeoutSeconds = 10,
                StreamIdleTimeoutSeconds = 5,
                ServerErrorCooldownSeconds = 20,
                DefaultCooldownSeconds = 60,
                MaxCooldownSeconds = 600
            },
            Weights = new WeightsConfig(),
            Budget = new BudgetConfig()
        };
    }

    public static RouterConfig Model(this RouterConfig cfg, string connection, string model, bool? free = null,
        decimal? inCost = null, decimal? outCost = null, bool? tools = null, bool? vision = null,
        bool? json = null, int? priority = null, List<string>? tags = null)
    {
        cfg.ModelOverrides.Add(new ModelOverride
        {
            Connection = connection,
            Model = model,
            Free = free,
            CostInputPerMillion = inCost ?? (free == true ? 0m : null),
            CostOutputPerMillion = outCost ?? (free == true ? 0m : null),
            Tools = tools,
            Vision = vision,
            JsonMode = json,
            Priority = priority,
            Tags = tags
        });
        return cfg;
    }

    public static RouterConfig Profile(this RouterConfig cfg, Action<ProfileConfig> action)
    {
        action(cfg.Profiles[0]);
        return cfg;
    }

    public static RouterConfig MaxAttempts(this RouterConfig cfg, int attempts)
    {
        cfg.Routing.MaxAttempts = attempts;
        return cfg;
    }
}

public sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FakeTimeProvider(DateTimeOffset? start = null) =>
        _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;
    public override long GetTimestamp() => _now.UtcTicks;

    public void Advance(TimeSpan by) => _now += by;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        new NoopTimer();

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public sealed class TestHost : IAsyncDisposable
{
    private readonly string _dir;

    public RouterApplication Router { get; }
    public FakeTransport Transport { get; }
    public HttpClient Client { get; }
    public string ClientKey { get; }
    public string AdminPassword { get; }
    public string BaseUrl => Router.ListenUrl;

    private TestHost(RouterApplication router, FakeTransport transport, HttpClient client,
        string clientKey, string adminPassword, string dir)
    {
        Router = router;
        Transport = transport;
        Client = client;
        ClientKey = clientKey;
        AdminPassword = adminPassword;
        _dir = dir;
    }

    public static async Task<TestHost> StartAsync(RouterConfig config, FakeTransport transport,
        TimeProvider? time = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "lightrouter-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);

        var router = LightRouterHost.Build(new RuntimeOptions
        {
            DataDir = dir,
            ListenUrl = "http://127.0.0.1:0",
            Transport = transport,
            RefreshCatalogOnStartup = false,
            EnableBackgroundServices = false,
            Time = time ?? TimeProvider.System
        });

        var applied = router.Store.Apply(config, makeBackup: false);
        if (!applied.Ok)
            throw new InvalidOperationException("Test config rejected: " + string.Join("; ", applied.Errors));

        await router.StartAsync();

        var http = new HttpClient { BaseAddress = new Uri(router.ListenUrl + "/"), Timeout = TimeSpan.FromSeconds(20) };
        var clientKey = router.Store.GetClientKey() ?? "";
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clientKey);

        return new TestHost(router, transport, http, clientKey, router.Store.GetAdminPassword() ?? "", dir);
    }

    public Task<HttpResponseMessage> ChatAsync(object body) => ChatAsync(JsonSerializer.Serialize(body, JsonDefaults.Api));

    public async Task<HttpResponseMessage> ChatAsync(string json)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await Client.PostAsync("v1/chat/completions", content);
    }

    public async Task<HttpResponseMessage> AdminAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        request.Headers.Add("X-Admin-Password", AdminPassword);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonDefaults.Api), Encoding.UTF8, "application/json");
        return await Client.SendAsync(request);
    }

    public async Task<JsonNode> AdminJsonAsync(string path)
    {
        var response = await AdminAsync(HttpMethod.Get, path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"GET {path} -> {(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    public static async Task<JsonNode> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonNode.Parse(text) ?? new JsonObject();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Router.StopAsync();
        try { await Router.App.DisposeAsync(); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }
}
