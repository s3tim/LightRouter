using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using LightRouter.Configuration;
using LightRouter.Providers;
using Xunit;

namespace LightRouter.Tests;

public class ResponsesTests
{
    private static object Request(bool stream = false, string? system = null) => new
    {
        model = "auto",
        stream,
        messages = system is null
            ? new object[] { new { role = "user", content = "hello" } }
            : new object[] { new { role = "system", content = system }, new { role = "user", content = "hello" } },
        max_tokens = 64
    };

    private static RouterConfig Config(params ConnectionConfig[] conns)
    {
        var config = B.Config(Modes.ZeroCost, conns);
        foreach (var c in conns) config.Model(c.Id, c.AllowedModels[0], free: true);
        return config;
    }

    private static ConnectionConfig ResponsesConn(string id, params string[] models)
    {
        var c = B.Conn(id, models);
        c.WireApi = "responses";
        c.ChatPath = "/responses";
        return c;
    }

    private static HttpResponseMessage ResponsesSse(params string[] events)
    {
        var sb = new StringBuilder();
        foreach (var evt in events)
        {
            sb.Append("event: x\n");
            sb.Append("data: ").Append(evt).Append("\n\n");
        }
        var content = new StringContent(sb.ToString(), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static string Delta(string text) =>
        new JsonObject
        {
            ["type"] = "response.output_text.delta",
            ["delta"] = text
        }.ToJsonString();

    private static string Completed(string text, int inTok = 12, int outTok = 7) =>
        new JsonObject
        {
            ["type"] = "response.completed",
            ["response"] = new JsonObject
            {
                ["id"] = "resp_1",
                ["status"] = "completed",
                ["output"] = new JsonArray(new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "output_text",
                        ["text"] = text
                    })
                }),
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = inTok,
                    ["output_tokens"] = outTok,
                    ["total_tokens"] = inTok + outTok
                }
            }
        }.ToJsonString();

    [Fact]
    public async Task NonStream_AggregatesResponsesSseIntoChatCompletion()
    {
        var config = Config(ResponsesConn("om", "gpt-6-astra"));
        var transport = new FakeTransport(_ => ResponsesSse(
            ": keepalive",
            new JsonObject { ["type"] = "response.created", ["response"] = new JsonObject { ["id"] = "resp_1" } }.ToJsonString(),
            Delta("Hel"),
            Delta("lo"),
            Completed("Hello")));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request(stream: false, system: "Be brief."));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(text)!;
        Assert.Equal("chat.completion", json["object"]?.GetValue<string>());
        Assert.Equal("Hello", json["choices"]![0]!["message"]!["content"]?.GetValue<string>());
        Assert.Equal("stop", json["choices"]![0]!["finish_reason"]?.GetValue<string>());
        Assert.Equal(12, json["usage"]!["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(7, json["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Equal(19, json["usage"]!["total_tokens"]?.GetValue<int>());

        Assert.Equal(1, transport.CallCount);
        var call = transport.Calls[0];
        Assert.EndsWith("/responses", call.Url);
        Assert.Equal("gpt-6-astra", call.ModelId);
        Assert.True(call.Json!["stream"]!.GetValue<bool>());
        Assert.False(call.Json!["store"]!.GetValue<bool>());
        Assert.Equal("Be brief.", call.Json!["instructions"]?.GetValue<string>());
        Assert.Equal("hello", call.Json!["input"]![0]!["content"]?.GetValue<string>());
        Assert.Equal(64, call.Json!["max_output_tokens"]?.GetValue<int>());
    }

    [Fact]
    public async Task Stream_TranslatesResponsesEventsToChatChunks()
    {
        var config = Config(ResponsesConn("om", "gpt-6-astra"));
        var transport = new FakeTransport(_ => ResponsesSse(
            ": PING",
            Delta("Hel"),
            Delta("lo"),
            Completed("Hello")));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request(stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("chat.completion.chunk", text);
        Assert.Contains("\"content\":\"Hel\"", text);
        Assert.Contains("\"content\":\"lo\"", text);
        Assert.Contains("\"finish_reason\":\"stop\"", text);
        Assert.Contains("\"prompt_tokens\":12", text);
        Assert.Contains("[DONE]", text);
        // The full text must not be duplicated after the deltas.
        Assert.DoesNotContain("\"content\":\"Hello\"", text);
        Assert.Equal(1, transport.CallCount);
        Assert.True(transport.Calls[0].Json!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task FailedResponseEvent_FallsBackToNextModel()
    {
        var config = B.Config(Modes.ZeroCost, ResponsesConn("om", "gpt-6-astra"), B.Conn("b", "m2"))
            .Model("om", "gpt-6-astra", free: true, priority: 300)
            .Model("b", "m2", free: true, priority: 100)
            .MaxAttempts(3);

        var transport = new FakeTransport(call => call.ModelId == "gpt-6-astra"
            ? ResponsesSse(new JsonObject
            {
                ["type"] = "response.failed",
                ["response"] = new JsonObject
                {
                    ["status"] = "failed",
                    ["error"] = new JsonObject { ["message"] = "upstream exploded" }
                }
            }.ToJsonString())
            : Mock.Completion("m2", "fallback ok"));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request());
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("fallback ok", text);
        Assert.Equal(2, transport.CallCount);
        Assert.True(transport.Calls[0].Json!["stream"]!.GetValue<bool>());
        Assert.False(transport.Calls[1].Json!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ToolCallsAndHistory_AreConvertedBothWays()
    {
        var config = Config(ResponsesConn("om", "gpt-6-astra"));
        var args1 = new JsonObject
        {
            ["type"] = "response.output_item.added",
            ["output_index"] = 0,
            ["item"] = new JsonObject
            {
                ["type"] = "function_call",
                ["id"] = "fc_1",
                ["call_id"] = "call_1",
                ["name"] = "get_weather",
                ["arguments"] = ""
            }
        }.ToJsonString();
        var args2 = new JsonObject
        {
            ["type"] = "response.function_call_arguments.delta",
            ["item_id"] = "fc_1",
            ["output_index"] = 0,
            ["delta"] = "{\"city\":\"Moscow\"}"
        }.ToJsonString();
        var done = new JsonObject
        {
            ["type"] = "response.completed",
            ["response"] = new JsonObject
            {
                ["id"] = "resp_tool",
                ["status"] = "completed",
                ["output"] = new JsonArray(new JsonObject
                {
                    ["type"] = "function_call",
                    ["id"] = "fc_1",
                    ["call_id"] = "call_1",
                    ["name"] = "get_weather",
                    ["arguments"] = "{\"city\":\"Moscow\"}"
                }),
                ["usage"] = new JsonObject { ["input_tokens"] = 20, ["output_tokens"] = 8, ["total_tokens"] = 28 }
            }
        }.ToJsonString();

        var transport = new FakeTransport(_ => ResponsesSse(args1, args2, done));

        await using var host = await TestHost.StartAsync(config, transport);
        var body = new
        {
            model = "auto",
            stream = false,
            max_tokens = 64,
            messages = new object[]
            {
                new { role = "user", content = "Weather?" },
                new
                {
                    role = "assistant",
                    content = (string?)null,
                    tool_calls = new[]
                    {
                        new
                        {
                            id = "call_1",
                            type = "function",
                            function = new { name = "get_weather", arguments = "{\"city\":\"Moscow\"}" }
                        }
                    }
                },
                new { role = "tool", tool_call_id = "call_1", content = "{\"temp\":-3}" }
            },
            tools = new[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = "get_weather",
                        description = "Get weather",
                        parameters = new { type = "object", properties = new { city = new { type = "string" } } }
                    }
                }
            },
            tool_choice = "auto"
        };

        var response = await host.ChatAsync(body);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(text)!;
        var choice = json["choices"]![0]!;
        Assert.Equal("tool_calls", choice["finish_reason"]?.GetValue<string>());
        var tc = choice["message"]!["tool_calls"]![0]!;
        Assert.Equal("call_1", tc["id"]?.GetValue<string>());
        Assert.Equal("get_weather", tc["function"]!["name"]?.GetValue<string>());
        Assert.Equal("{\"city\":\"Moscow\"}", tc["function"]!["arguments"]?.GetValue<string>());

        var sent = transport.Calls[0].Json!;
        Assert.Equal("function", sent["tools"]![0]!["type"]?.GetValue<string>());
        Assert.Equal("get_weather", sent["tools"]![0]!["name"]?.GetValue<string>());
        Assert.Equal("function_call", sent["input"]![1]!["type"]?.GetValue<string>());
        Assert.Equal("call_1", sent["input"]![1]!["call_id"]?.GetValue<string>());
        Assert.Equal("function_call_output", sent["input"]![2]!["type"]?.GetValue<string>());
        Assert.Equal("{\"temp\":-3}", sent["input"]![2]!["output"]?.GetValue<string>());
        Assert.Equal("auto", sent["tool_choice"]?.GetValue<string>());
    }

    [Fact]
    public async Task ModelBalance403_CoolsOnlyThatModel_NotWholeConnection()
    {
        var config = B.Config(Modes.ZeroCost, ResponsesConn("om", "gpt-6-astra", "gpt-6.1-sol"))
            .Model("om", "gpt-6-astra", free: true, priority: 300)
            .Model("om", "gpt-6.1-sol", free: true, priority: 100)
            .MaxAttempts(3);
        var transport = new FakeTransport(call => call.ModelId == "gpt-6-astra"
            ? Mock.Error(403, "Your gpt-6-astra balance is used up; using gpt-6.1-sol adds to it.")
            : ResponsesSse(Delta("ok"), Completed("ok")));

        await using var host = await TestHost.StartAsync(config, transport);
        var response = await host.ChatAsync(Request());
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("ok", text);
        Assert.Equal(2, transport.CallCount);
        Assert.Equal("gpt-6-astra", transport.Calls[0].ModelId);
        Assert.Equal("gpt-6.1-sol", transport.Calls[1].ModelId);
    }

    [Fact]
    public void ConfigValidator_AcceptsOnlyKnownWireApis()
    {
        var ok = Config(ResponsesConn("om", "gpt-6-astra"));
        ConfigValidator.Normalize(ok);
        var okResult = ConfigValidator.Validate(ok);
        Assert.True(okResult.Ok, string.Join("; ", okResult.Errors));
        Assert.Equal("responses", ok.Connections[0].WireApi);

        var bad = Config(B.Conn("x", "m"));
        bad.Connections[0].WireApi = "grpc";
        ConfigValidator.Normalize(bad);
        var badResult = ConfigValidator.Validate(bad);
        Assert.False(badResult.Ok);
        Assert.Contains(badResult.Errors, e => e.Contains("WireApi"));
    }
}
