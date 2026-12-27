using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LightRouter.Providers;

/// <summary>
/// Translates between OpenAI Chat Completions (the router's public API) and the
/// Anthropic Messages API (connection wireApi = "anthropic"), used by Anthropic-compatible
/// gateways. The router always asks the upstream for a stream and either relays translated
/// chat.completion.chunk SSE or aggregates the stream into one chat.completion JSON.
/// </summary>
public static class AnthropicWire
{
    public const string WireChat = "chat";
    public const string WireResponses = "responses";
    public const string WireAnthropic = "anthropic";

    public static bool IsAnthropic(string? wireApi) =>
        string.Equals(wireApi?.Trim(), WireAnthropic, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ request

    /// <summary>Builds an Anthropic Messages request from a Chat Completions body.</summary>
    public static JsonObject BuildRequestBody(JsonObject chat, string modelId, int? maxOutputTokens = null,
        string? systemPrefix = null)
    {
        var body = new JsonObject
        {
            ["model"] = modelId,
            ["stream"] = true
        };

        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(systemPrefix)) systemParts.Add(systemPrefix!.Trim());
        var turns = new List<(string Role, List<JsonObject> Blocks)>();

        void AddTurn(string role, List<JsonObject> blocks)
        {
            if (blocks.Count == 0) return;
            if (turns.Count > 0 && turns[^1].Role == role)
                turns[^1].Blocks.AddRange(blocks);
            else
                turns.Add((role, blocks));
        }

        if (chat["messages"] is JsonArray messages)
        {
            foreach (var node in messages)
            {
                if (node is not JsonObject msg) continue;
                var role = (StringValue(msg["role"]) ?? "user").Trim().ToLowerInvariant();

                if (role is "system" or "developer")
                {
                    var text = ExtractText(msg["content"]);
                    if (!string.IsNullOrEmpty(text)) systemParts.Add(text);
                    continue;
                }

                if (role == "user")
                {
                    AddTurn("user", ConvertUserBlocks(msg["content"]));
                    continue;
                }

                if (role == "assistant")
                {
                    var blocks = new List<JsonObject>();
                    var text = ExtractText(msg["content"]);
                    if (!string.IsNullOrEmpty(text))
                        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });

                    if (msg["tool_calls"] is JsonArray calls)
                    {
                        foreach (var tc in calls.OfType<JsonObject>())
                        {
                            if (tc["function"] is not JsonObject fn) continue;
                            blocks.Add(new JsonObject
                            {
                                ["type"] = "tool_use",
                                ["id"] = StringValue(tc["id"]) ?? "call_" + Guid.NewGuid().ToString("N")[..16],
                                ["name"] = StringValue(fn["name"]) ?? "",
                                ["input"] = ArgumentsToInput(fn["arguments"])
                            });
                        }
                    }
                    AddTurn("assistant", blocks);
                    continue;
                }

                if (role == "tool")
                {
                    var blocks = new List<JsonObject>
                    {
                        new()
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = StringValue(msg["tool_call_id"]) ?? "",
                            ["content"] = ExtractText(msg["content"])
                        }
                    };
                    AddTurn("user", blocks);
                    continue;
                }

                // Unknown roles: keep their text so nothing is silently lost.
                var fallback = ExtractText(msg["content"]);
                if (!string.IsNullOrEmpty(fallback))
                    AddTurn("user", new List<JsonObject> { new() { ["type"] = "text", ["text"] = fallback } });
            }
        }

        var messageArray = new JsonArray();
        foreach (var (role, blocks) in turns)
        {
            var content = new JsonArray();
            foreach (var b in blocks) content.Add(b);
            messageArray.Add(new JsonObject { ["role"] = role, ["content"] = content });
        }
        if (messageArray.Count == 0)
            messageArray.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "" }) });
        body["messages"] = messageArray;

        if (systemParts.Count > 0)
            body["system"] = string.Join("\n\n", systemParts);

        int? requestedMax = null;
        if (TryInt(chat["max_completion_tokens"], out var mc)) requestedMax = mc;
        else if (TryInt(chat["max_tokens"], out var mt)) requestedMax = mt;
        int maxTokens;
        if (requestedMax is int rm && rm > 0)
            maxTokens = maxOutputTokens is int cap && cap > 0 ? Math.Min(rm, cap) : rm;
        else if (maxOutputTokens is int capOnly && capOnly > 0)
            maxTokens = capOnly;
        else
            maxTokens = 4096;
        body["max_tokens"] = Math.Max(1, maxTokens);

        CopyNumberIfPresent(chat, body, "temperature");
        CopyNumberIfPresent(chat, body, "top_p");
        CopyNumberIfPresent(chat, body, "top_k");

        if (chat["stop"] is JsonValue stopValue && stopValue.TryGetValue<string>(out var stopString) && stopString.Length > 0)
            body["stop_sequences"] = new JsonArray(stopString);
        else if (chat["stop"] is JsonArray stopArray && stopArray.Count > 0)
        {
            var sequences = new JsonArray();
            foreach (var s in stopArray)
                if (s is JsonValue sv && sv.TryGetValue<string>(out var str) && str.Length > 0)
                    sequences.Add(str);
            if (sequences.Count > 0) body["stop_sequences"] = sequences;
        }

        if (StringValue(chat["user"]) is string user && user.Length > 0)
            body["metadata"] = new JsonObject { ["user_id"] = user };

        if (chat["thinking"] is JsonObject thinking)
            body["thinking"] = thinking.DeepClone();
        else if (StringValue(chat["reasoning_effort"]) is string effort && effort.Length > 0)
            body["thinking"] = new JsonObject { ["type"] = "adaptive" };

        if (chat["output_config"] is JsonObject outputConfig)
            body["output_config"] = outputConfig.DeepClone();
        else if (StringValue(chat["reasoning_effort"]) is string effort2 && effort2.Length > 0)
            body["output_config"] = new JsonObject { ["effort"] = effort2 };

        if (chat["response_format"] is JsonObject rf &&
            StringValue(rf["type"]) == "json_schema" && rf["json_schema"] is JsonObject js && js["schema"] is JsonNode schema)
        {
            var oc = body["output_config"] as JsonObject ?? new JsonObject();
            oc["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = schema.DeepClone() };
            body["output_config"] = oc;
        }

        var convertedTools = new JsonArray();
        if (chat["tools"] is JsonArray tools)
        {
            foreach (var t in tools.OfType<JsonObject>())
            {
                if (!string.Equals(StringValue(t["type"]), "function", StringComparison.OrdinalIgnoreCase) ||
                    t["function"] is not JsonObject fn) continue;
                var item = new JsonObject
                {
                    ["name"] = StringValue(fn["name"]) ?? "",
                    ["input_schema"] = fn["parameters"] is JsonNode parameters
                        ? parameters.DeepClone()
                        : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                };
                if (StringValue(fn["description"]) is string description && description.Length > 0)
                    item["description"] = description;
                convertedTools.Add(item);
            }
        }
        if (convertedTools.Count > 0)
        {
            body["tools"] = convertedTools;
            if (chat["tool_choice"] is JsonNode choice)
            {
                if (choice is JsonValue cv && cv.TryGetValue<string>(out var cs))
                {
                    var mapped = cs.Trim().ToLowerInvariant() switch
                    {
                        "auto" => "auto",
                        "required" => "any",
                        "none" => "none",
                        "any" => "any",
                        _ => null
                    };
                    if (mapped is not null) body["tool_choice"] = new JsonObject { ["type"] = mapped };
                }
                else if (choice is JsonObject co)
                {
                    if (StringValue(co["type"]) == "function" && co["function"] is JsonObject cfn &&
                        StringValue(cfn["name"]) is string fnName)
                    {
                        body["tool_choice"] = new JsonObject { ["type"] = "tool", ["name"] = fnName };
                    }
                    else if (StringValue(co["type"]) is string ct && ct is "auto" or "any" or "none" or "tool")
                    {
                        body["tool_choice"] = co.DeepClone();
                    }
                }
            }
        }

        return body;
    }

    /// <summary>Minimal probe request used by the panel's "check" button.</summary>
    public static JsonObject BuildProbeRequest(string modelId, string? systemPrefix = null)
    {
        var chat = new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "ping" }),
            ["max_tokens"] = 16
        };
        return BuildRequestBody(chat, modelId, null, systemPrefix);
    }

    private static List<JsonObject> ConvertUserBlocks(JsonNode? content)
    {
        var blocks = new List<JsonObject>();
        if (content is JsonValue sv && sv.TryGetValue<string>(out var s))
        {
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = s });
            return blocks;
        }

        if (content is JsonArray arr)
        {
            foreach (var p in arr.OfType<JsonObject>())
            {
                var t = StringValue(p["type"])?.ToLowerInvariant();
                if (t is "text" or "input_text")
                {
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = StringValue(p["text"]) ?? "" });
                }
                else if (t is "image_url" or "input_image")
                {
                    string? url = null;
                    if (p["image_url"] is JsonObject iuo) url = StringValue(iuo["url"]);
                    else url = StringValue(p["image_url"]) ?? StringValue(p["url"]);
                    if (string.IsNullOrEmpty(url)) continue;
                    blocks.Add(BuildImageBlock(url!));
                }
                else if (p["text"] is JsonValue tv && tv.TryGetValue<string>(out var anyText))
                {
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = anyText });
                }
            }
        }
        return blocks;
    }

    private static JsonObject BuildImageBlock(string url)
    {
        const string prefix = "data:";
        if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            if (comma > prefix.Length)
            {
                var header = url.Substring(prefix.Length, comma - prefix.Length);
                var semi = header.IndexOf(';');
                var mediaType = semi > 0 ? header[..semi] : header;
                var data = url[(comma + 1)..];
                return new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = mediaType,
                        ["data"] = data
                    }
                };
            }
        }
        return new JsonObject
        {
            ["type"] = "image",
            ["source"] = new JsonObject { ["type"] = "url", ["url"] = url }
        };
    }

    private static string ExtractText(JsonNode? content)
    {
        if (content is null) return "";
        if (content is JsonValue sv && sv.TryGetValue<string>(out var s)) return s;
        if (content is JsonArray arr)
        {
            var parts = new List<string>();
            foreach (var item in arr)
            {
                if (item is JsonValue iv && iv.TryGetValue<string>(out var istr))
                {
                    parts.Add(istr);
                    continue;
                }
                if (item is JsonObject io)
                {
                    var t = StringValue(io["type"])?.ToLowerInvariant();
                    if (t is "text" or "input_text" or "output_text")
                    {
                        var text = StringValue(io["text"]);
                        if (!string.IsNullOrEmpty(text)) parts.Add(text);
                    }
                    else if (t is "image_url" or "input_image")
                    {
                        parts.Add("[image]");
                    }
                    else if (io["text"] is JsonValue tv && tv.TryGetValue<string>(out var anyText))
                    {
                        parts.Add(anyText);
                    }
                }
            }
            return string.Join("\n", parts);
        }
        return "";
    }

    private static JsonObject ArgumentsToInput(JsonNode? args)
    {
        if (args is null) return new JsonObject();
        if (args is JsonValue v && v.TryGetValue<string>(out var s))
        {
            if (string.IsNullOrWhiteSpace(s)) return new JsonObject();
            try
            {
                if (JsonNode.Parse(s) is JsonObject obj) return obj;
            }
            catch (JsonException) { /* fall through */ }
            return new JsonObject();
        }
        if (args is JsonObject direct) return direct.DeepClone().AsObject();
        return new JsonObject();
    }

    private static string? StringValue(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
        if (v.TryGetValue<double>(out var d) && d is >= int.MinValue and <= int.MaxValue) { value = (int)d; return true; }
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) { value = p; return true; }
        return false;
    }

    private static void CopyNumberIfPresent(JsonObject from, JsonObject to, string name)
    {
        if (from[name] is JsonValue v &&
            (v.TryGetValue<double>(out _) || v.TryGetValue<int>(out _)))
            to[name] = v.DeepClone();
    }

    // ------------------------------------------------------------------ stream events

    /// <summary>Reads data: payloads of an Anthropic Messages SSE stream as JSON events.</summary>
    public static IAsyncEnumerable<JsonObject> ReadEventsAsync(Stream stream, int idleTimeoutSeconds,
        CancellationToken ct) => ResponsesWire.ReadEventsAsync(stream, idleTimeoutSeconds, ct);

    // ------------------------------------------------------------------ accumulator

    public sealed class ToolCallState
    {
        public int Index { get; set; }
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? InitialInput { get; set; }
        public StringBuilder Args { get; } = new();
    }

    public sealed class AnthropicResult
    {
        public bool Completed { get; set; }
        public bool Failed { get; set; }
        public string? Error { get; set; }
        public string? MessageId { get; set; }
        public string? Model { get; set; }
        public string? StopReason { get; set; }
        public StringBuilder Text { get; } = new();
        public List<ToolCallState> ToolCalls { get; } = new();
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long CacheCreationTokens { get; set; }
        public long OutputTokens { get; set; }
        public bool HasUsage { get; set; }

        public long PromptTokens => InputTokens + CacheReadTokens + CacheCreationTokens;

        public string FinishReason =>
            ToolCalls.Count > 0 || StopReason == "tool_use" ? "tool_calls"
            : StopReason is "max_tokens" or "model_context_window_exceeded" ? "length"
            : StopReason == "refusal" ? "content_filter"
            : "stop";
    }

    /// <summary>Applies one Anthropic Messages stream event to an accumulator.</summary>
    public static void ApplyEvent(JsonObject evt, AnthropicResult result)
    {
        var type = StringValue(evt["type"]) ?? "";
        switch (type)
        {
            case "message_start":
                if (evt["message"] is JsonObject msg)
                {
                    if (StringValue(msg["id"]) is string id && id.Length > 0) result.MessageId = id;
                    if (StringValue(msg["model"]) is string model && model.Length > 0) result.Model = model;
                    if (msg["usage"] is JsonObject usage) ApplyUsage(usage, result, replace: true);
                }
                break;

            case "content_block_start":
                if (evt["content_block"] is JsonObject block)
                {
                    var blockType = StringValue(block["type"]);
                    var index = TryInt(evt["index"], out var idx) ? idx : result.ToolCalls.Count;
                    if (blockType == "text")
                    {
                        if (StringValue(block["text"]) is string text && text.Length > 0)
                            result.Text.Append(text);
                    }
                    else if (blockType == "tool_use")
                    {
                        var tc = new ToolCallState
                        {
                            Index = index,
                            Id = StringValue(block["id"]) ?? "",
                            Name = StringValue(block["name"]) ?? ""
                        };
                        if (block["input"] is JsonObject input && input.Count > 0)
                            tc.InitialInput = input.ToJsonString();
                        result.ToolCalls.Add(tc);
                    }
                }
                break;

            case "content_block_delta":
                if (evt["delta"] is JsonObject delta)
                {
                    var deltaType = StringValue(delta["type"]);
                    if (deltaType == "text_delta")
                    {
                        if (StringValue(delta["text"]) is string text && text.Length > 0)
                            result.Text.Append(text);
                    }
                    else if (deltaType == "input_json_delta")
                    {
                        if (StringValue(delta["partial_json"]) is string partial && partial.Length > 0)
                        {
                            var tc = FindToolCall(result, evt);
                            tc?.Args.Append(partial);
                        }
                    }
                }
                break;

            case "message_delta":
                if (evt["delta"] is JsonObject md && StringValue(md["stop_reason"]) is string stop && stop.Length > 0)
                    result.StopReason = stop;
                if (evt["usage"] is JsonObject usageDelta) ApplyUsage(usageDelta, result, replace: false);
                break;

            case "message_stop":
                result.Completed = true;
                break;

            case "error":
                result.Failed = true;
                result.Error = ExtractErrorFromEvent(evt) ?? "upstream error";
                break;
        }
    }

    /// <summary>Fills state from a complete (non-streaming) Anthropic Messages response object.</summary>
    public static void ApplyMessage(JsonObject msg, AnthropicResult result)
    {
        if (StringValue(msg["id"]) is string id && id.Length > 0) result.MessageId = id;
        if (StringValue(msg["model"]) is string model && model.Length > 0) result.Model = model;
        if (StringValue(msg["stop_reason"]) is string stop && stop.Length > 0) result.StopReason = stop;
        if (msg["usage"] is JsonObject usage) ApplyUsage(usage, result, replace: true);

        if (msg["content"] is not JsonArray content) return;
        foreach (var item in content.OfType<JsonObject>())
        {
            var type = StringValue(item["type"]);
            if (type == "text")
            {
                if (StringValue(item["text"]) is string text && text.Length > 0)
                    result.Text.Append(text);
            }
            else if (type == "tool_use")
            {
                var tc = new ToolCallState
                {
                    Index = result.ToolCalls.Count,
                    Id = StringValue(item["id"]) ?? "",
                    Name = StringValue(item["name"]) ?? ""
                };
                if (item["input"] is JsonObject input && input.Count > 0)
                    tc.InitialInput = input.ToJsonString();
                result.ToolCalls.Add(tc);
            }
        }
    }

    private static void ApplyUsage(JsonObject usage, AnthropicResult result, bool replace)
    {
        var any = false;
        if (TryLong(usage["input_tokens"], out var input))
        {
            if (replace || result.InputTokens == 0) result.InputTokens = input;
            any = true;
        }
        if (TryLong(usage["cache_read_input_tokens"], out var cacheRead))
        {
            result.CacheReadTokens = cacheRead;
            any = true;
        }
        if (TryLong(usage["cache_creation_input_tokens"], out var cacheCreate))
        {
            result.CacheCreationTokens = cacheCreate;
            any = true;
        }
        if (TryLong(usage["output_tokens"], out var output))
        {
            result.OutputTokens = output;
            any = true;
        }
        if (any) result.HasUsage = true;
    }

    private static ToolCallState? FindToolCall(AnthropicResult result, JsonObject evt)
    {
        if (TryInt(evt["index"], out var idx))
        {
            var byIndex = result.ToolCalls.FirstOrDefault(x => x.Index == idx);
            if (byIndex is not null) return byIndex;
        }
        return result.ToolCalls.Count > 0 ? result.ToolCalls[^1] : null;
    }

    private static bool TryLong(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<double>(out var d)) { value = (long)d; return true; }
        return false;
    }

    public static string? ExtractErrorFromEvent(JsonObject evt)
    {
        if (evt["error"] is JsonObject errorObj)
            return StringValue(errorObj["message"]) ?? StringValue(errorObj["type"]) ?? StringValue(errorObj["code"]);
        if (evt["error"] is JsonValue ev && ev.TryGetValue<string>(out var es)) return es;
        return StringValue(evt["message"]) ?? StringValue(evt["code"]) ?? StringValue(evt["type"]);
    }

    // ------------------------------------------------------------------ chat completion output

    public static JsonObject BuildChatCompletion(AnthropicResult r, string modelId)
    {
        var message = new JsonObject { ["role"] = "assistant" };
        var text = r.Text.ToString();

        if (r.ToolCalls.Count > 0)
        {
            if (text.Length > 0) message["content"] = text;
            var calls = new JsonArray();
            foreach (var tc in r.ToolCalls)
            {
                var args = tc.Args.Length > 0 ? tc.Args.ToString() : (tc.InitialInput ?? "{}");
                calls.Add(new JsonObject
                {
                    ["id"] = string.IsNullOrEmpty(tc.Id) ? "call_" + Guid.NewGuid().ToString("N")[..16] : tc.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tc.Name,
                        ["arguments"] = args
                    }
                });
            }
            message["tool_calls"] = calls;
        }
        else
        {
            message["content"] = text;
        }

        var root = new JsonObject
        {
            ["id"] = "chatcmpl-" + (string.IsNullOrEmpty(r.MessageId) ? Guid.NewGuid().ToString("N") : r.MessageId),
            ["object"] = "chat.completion",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = modelId,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = message,
                ["finish_reason"] = r.FinishReason
            })
        };
        if (r.HasUsage)
        {
            var promptTokens = r.PromptTokens;
            root["usage"] = new JsonObject
            {
                ["prompt_tokens"] = promptTokens,
                ["completion_tokens"] = r.OutputTokens,
                ["total_tokens"] = promptTokens + r.OutputTokens
            };
        }
        return root;
    }
}
