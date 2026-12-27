using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using LightRouter.Configuration;
using LightRouter.Providers;
using Xunit;

namespace LightRouter.Tests;

public class AnthropicTests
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

    private static ConnectionConfig AnthropicConn(string id, params string[] models)
    {
        var c = B.Conn(id, models);
        c.WireApi = "anthropic";
        c.ChatPath = "/messages";
        return c;
    }

    private static HttpResponseMessage AnthropicSse(params string[] events)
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

    private static string Evt(JsonObject evt) => evt.ToJsonString();

    private static string MessageStart(string id = "msg_1", long input = 10, long cacheRead = 2) =>
        Evt(new JsonObject
        {
            ["type"] = "message_start",
            ["message"] = new JsonObject
            {
                ["id"] = id,
                ["model"] = "claude-fable-5-2",
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = input,
                    ["cache_read_input_tokens"] = cacheRead,
                    ["output_tokens"] = 0
                }
            }
        });

    private static string TextDelta(string text) =>
        Evt(new JsonObject
        {
            ["type"] = "content_block_delta",
            ["index"] = 0,
            ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text }
        });

    private static string MessageDelta(string stopReason, long output = 7) =>
        Evt(new JsonObject
        {
            ["type"] = "message_delta",
            ["delta"] = new JsonObject { ["stop_reason"] = stopReason },
            ["usage"] = new JsonObject { ["output_tokens"] = output }
        });

    private static string MessageStop() =>
        Evt(new JsonObject { ["type"] = "message_stop" });

    [Fact]
    public async Task NonStream_AggregatesAnthropicSseIntoChatCompletion()
    {
        var conn = AnthropicConn("xc", "claude-fable-5-2");
        conn.SystemPromptPrefix = "You are Claude Code, Anthropic's official CLI for Claude.";
        var config = Config(conn);
        var transport = new FakeTransport(_ => AnthropicSse(
            ": keepalive",
            MessageStart(),
            Evt(new JsonObject
            {
                ["type"] = "content_block_start",
                ["index"] = 0,
                ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" }
            }),
            TextDelta("Hel"),
            TextDelta("lo"),
            Evt(new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }),
            MessageDelta("end_turn"),
            MessageStop()));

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
        Assert.EndsWith("/messages", call.Url);
        Assert.Equal("claude-fable-5-2", call.ModelId);
        Assert.True(call.Json!["stream"]!.GetValue<bool>());
        Assert.Equal("You are Claude Code, Anthropic's official CLI for Claude.\n\nBe brief.",
            call.Json!["system"]?.GetValue<string>());
        Assert.Equal(64, call.Json!["max_tokens"]?.GetValue<int>());
        Assert.Equal("hello", call.Json!["messages"]![0]!["content"]![0]!["text"]?.GetValue<string>());
    }

    [Fact]
    public async Task Stream_TranslatesAnthropicEventsToChatChunks()
    {
        var config = Config(AnthropicConn("xc", "claude-fable-5-2"));
        var transport = new FakeTransport(_ => AnthropicSse(
            ": ping",
            MessageStart(),
            Evt(new JsonObject
            {
                ["type"] = "content_block_start",
                ["index"] = 0,
                ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" }
            }),
            TextDelta("Hel"),
            TextDelta("lo"),
            Evt(new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }),
            MessageDelta("end_turn"),
            MessageStop()));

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
        Assert.DoesNotContain("\"content\":\"Hello\"", text);
        Assert.Equal(1, transport.CallCount);
        Assert.True(transport.Calls[0].Json!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ToolCallsAndHistory_AreConvertedBothWays()
    {
        var config = Config(AnthropicConn("xc", "claude-fable-5-2"));
        var transport = new FakeTransport(_ => AnthropicSse(
            MessageStart("msg_tool"),
            Evt(new JsonObject
            {
                ["type"] = "content_block_start",
                ["index"] = 0,
                ["content_block"] = new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = "toolu_1",
                    ["name"] = "get_weather",
                    ["input"] = new JsonObject()
                }
            }),
            Evt(new JsonObject
            {
                ["type"] = "content_block_delta",
                ["index"] = 0,
                ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = "{\"city\":" }
            }),
            Evt(new JsonObject
            {
                ["type"] = "content_block_delta",
                ["index"] = 0,
                ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = "\"Moscow\"}" }
            }),
            Evt(new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }),
            MessageDelta("tool_use", 8),
            MessageStop()));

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
        Assert.Equal("toolu_1", tc["id"]?.GetValue<string>());
        Assert.Equal("get_weather", tc["function"]!["name"]?.GetValue<string>());
        Assert.Equal("{\"city\":\"Moscow\"}", tc["function"]!["arguments"]?.GetValue<string>());

        var sent = transport.Calls[0].Json!;
        Assert.Equal("get_weather", sent["tools"]![0]!["name"]?.GetValue<string>());
        Assert.Equal("object", sent["tools"]![0]!["input_schema"]!["type"]?.GetValue<string>());
        Assert.Equal("auto", sent["tool_choice"]!["type"]?.GetValue<string>());
        Assert.Equal("assistant", sent["messages"]![1]!["role"]?.GetValue<string>());
        Assert.Equal("tool_use", sent["messages"]![1]!["content"]![0]!["type"]?.GetValue<string>());
        Assert.Equal("get_weather", sent["messages"]![1]!["content"]![0]!["name"]?.GetValue<string>());
        Assert.Equal("Moscow", sent["messages"]![1]!["content"]![0]!["input"]!["city"]?.GetValue<string>());
        Assert.Equal("user", sent["messages"]![2]!["role"]?.GetValue<string>());
        Assert.Equal("tool_result", sent["messages"]![2]!["content"]![0]!["type"]?.GetValue<string>());
        Assert.Equal("call_1", sent["messages"]![2]!["content"]![0]!["tool_use_id"]?.GetValue<string>());
        Assert.Equal("{\"temp\":-3}", sent["messages"]![2]!["content"]![0]!["content"]?.GetValue<string>());
    }

    [Fact]
    public async Task ErrorEvent_FallsBackToNextModel()
    {
        var config = B.Config(Modes.ZeroCost, AnthropicConn("xc", "claude-fable-5-2"), B.Conn("b", "m2"))
            .Model("xc", "claude-fable-5-2", free: true, priority: 300)
            .Model("b", "m2", free: true, priority: 100)
            .MaxAttempts(3);

        var transport = new FakeTransport(call => call.ModelId == "claude-fable-5-2"
            ? AnthropicSse(Evt(new JsonObject
            {
                ["type"] = "error",
                ["error"] = new JsonObject { ["type"] = "api_error", ["message"] = "No available accounts" }
            }))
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
    public void Request_MapsReasoningEffortAndSystemPrefix()
    {
        var chat = JsonNode.Parse("""
            {"messages":[{"role":"user","content":"hi"}],"reasoning_effort":"high","max_tokens":128}
            """)!.AsObject();
        var req = AnthropicWire.BuildRequestBody(chat, "claude-fable-5-2", null, "MARK");

        Assert.Equal("MARK", req["system"]?.GetValue<string>());
        Assert.True(req["stream"]!.GetValue<bool>());
        Assert.Equal(128, req["max_tokens"]?.GetValue<int>());
        Assert.Equal("adaptive", req["thinking"]!["type"]?.GetValue<string>());
        Assert.Equal("high", req["output_config"]!["effort"]?.GetValue<string>());
    }

    [Fact]
    public void ConfigValidator_AcceptsAnthropicWireApi()
    {
        var ok = Config(AnthropicConn("xc", "claude-fable-5-2"));
        ConfigValidator.Normalize(ok);
        var okResult = ConfigValidator.Validate(ok);
        Assert.True(okResult.Ok, string.Join("; ", okResult.Errors));
        Assert.Equal("anthropic", ok.Connections[0].WireApi);

        var bad = Config(B.Conn("x", "m"));
        bad.Connections[0].WireApi = "grpc";
        ConfigValidator.Normalize(bad);
        var badResult = ConfigValidator.Validate(bad);
        Assert.False(badResult.Ok);
        Assert.Contains(badResult.Errors, e => e.Contains("WireApi"));
    }
}
