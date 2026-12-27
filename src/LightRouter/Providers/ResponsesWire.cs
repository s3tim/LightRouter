using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LightRouter.Providers;

/// <summary>
/// Translates between OpenAI Chat Completions (the router's public API) and the
/// OpenAI Responses API (connection wireApi = "responses"), used by providers such as
/// OpenMinds that only accept /responses and only with "stream": true.
/// The router always asks the upstream for a stream and either relays translated
/// chat.completion.chunk SSE or aggregates the stream into one chat.completion JSON.
/// </summary>
public static class ResponsesWire
{
    public const string WireChat = "chat";
    public const string WireResponses = "responses";
    public static readonly string[] All = { WireChat, WireResponses };

    public static bool IsResponses(string? wireApi) =>
        string.Equals(wireApi?.Trim(), WireResponses, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ request

    /// <summary>Builds a Responses API request from a Chat Completions body.</summary>
    public static JsonObject BuildRequestBody(JsonObject chat, string modelId, int? maxOutputTokens = null)
    {
        var body = new JsonObject
        {
            ["model"] = modelId,
            ["stream"] = true, // OpenMinds rejects non-streaming requests
            ["store"] = false
        };

        var instructions = new List<string>();
        var input = new JsonArray();

        if (chat["messages"] is JsonArray messages)
        {
            foreach (var node in messages)
            {
                if (node is not JsonObject msg) continue;
                var role = (msg["role"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : "user")
                    .Trim().ToLowerInvariant();

                if (role is "system" or "developer")
                {
                    var text = ExtractText(msg["content"]);
                    if (!string.IsNullOrEmpty(text)) instructions.Add(text);
                    continue;
                }

                if (role == "user")
                {
                    input.Add(ConvertUserMessage(msg));
                    continue;
                }

                if (role == "assistant")
                {
                    var text = ExtractText(msg["content"]);
                    if (!string.IsNullOrEmpty(text))
                        input.Add(new JsonObject { ["role"] = "assistant", ["content"] = text });

                    if (msg["tool_calls"] is JsonArray calls)
                    {
                        foreach (var tc in calls.OfType<JsonObject>())
                        {
                            if (tc["function"] is not JsonObject fn) continue;
                            input.Add(new JsonObject
                            {
                                ["type"] = "function_call",
                                ["call_id"] = StringValue(tc["id"]) ?? "",
                                ["name"] = StringValue(fn["name"]) ?? "",
                                ["arguments"] = ArgumentsToString(fn["arguments"])
                            });
                        }
                    }
                    continue;
                }

                if (role == "tool")
                {
                    input.Add(new JsonObject
                    {
                        ["type"] = "function_call_output",
                        ["call_id"] = StringValue(msg["tool_call_id"]) ?? "",
                        ["output"] = ExtractText(msg["content"])
                    });
                    continue;
                }

                // Unknown roles: keep their text so nothing is silently lost.
                var fallback = ExtractText(msg["content"]);
                if (!string.IsNullOrEmpty(fallback))
                    input.Add(new JsonObject { ["role"] = "user", ["content"] = fallback });
            }
        }

        if (instructions.Count > 0)
            body["instructions"] = string.Join("\n\n", instructions);
        body["input"] = input;

        int? maxOut = null;
        if (TryInt(chat["max_completion_tokens"], out var mc)) maxOut = mc;
        else if (TryInt(chat["max_tokens"], out var mt)) maxOut = mt;
        if (maxOut is int mo && mo > 0)
            body["max_output_tokens"] = maxOutputTokens is int cap && cap > 0 ? Math.Min(mo, cap) : mo;
        else if (maxOutputTokens is int capOnly && capOnly > 0)
            body["max_output_tokens"] = capOnly;

        CopyIfPresent(chat, body, "temperature");
        CopyIfPresent(chat, body, "top_p");
        CopyIfPresent(chat, body, "frequency_penalty");
        CopyIfPresent(chat, body, "presence_penalty");
        CopyIfPresent(chat, body, "parallel_tool_calls");
        if (StringValue(chat["user"]) is string user && user.Length > 0) body["user"] = user;

        if (StringValue(chat["reasoning_effort"]) is string effort && effort.Length > 0)
            body["reasoning"] = new JsonObject { ["effort"] = effort };

        if (chat["tools"] is JsonArray tools && tools.Count > 0)
        {
            var converted = new JsonArray();
            foreach (var t in tools.OfType<JsonObject>())
            {
                var type = StringValue(t["type"]);
                if (string.Equals(type, "function", StringComparison.OrdinalIgnoreCase) && t["function"] is JsonObject fn)
                {
                    var item = new JsonObject { ["type"] = "function" };
                    foreach (var name in new[] { "name", "description", "parameters", "strict" })
                        if (fn[name] is JsonNode v) item[name] = v.DeepClone();
                    converted.Add(item);
                }
                else
                {
                    converted.Add(t.DeepClone()); // built-in tools pass through
                }
            }
            if (converted.Count > 0) body["tools"] = converted;
        }

        if (chat["tool_choice"] is JsonNode choice)
        {
            if (choice is JsonObject co && StringValue(co["type"]) == "function" && co["function"] is JsonObject cfn)
                body["tool_choice"] = new JsonObject { ["type"] = "function", ["name"] = cfn["name"]?.DeepClone() };
            else if (choice is JsonValue || choice is JsonObject)
                body["tool_choice"] = choice.DeepClone();
        }

        if (chat["response_format"] is JsonObject rf)
        {
            var rfType = StringValue(rf["type"]);
            if (string.Equals(rfType, "json_object", StringComparison.OrdinalIgnoreCase))
            {
                body["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_object" } };
            }
            else if (string.Equals(rfType, "json_schema", StringComparison.OrdinalIgnoreCase) &&
                     rf["json_schema"] is JsonObject js)
            {
                var fmt = new JsonObject { ["type"] = "json_schema" };
                foreach (var name in new[] { "name", "description", "schema", "strict" })
                    if (js[name] is JsonNode v) fmt[name] = v.DeepClone();
                if (StringValue(fmt["name"]) is null or "") fmt["name"] = "response";
                body["text"] = new JsonObject { ["format"] = fmt };
            }
        }

        return body;
    }

    /// <summary>Minimal probe request used by the panel's "check" button.</summary>
    public static JsonObject BuildProbeRequest(string modelId)
    {
        var chat = new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "ping" }),
            ["max_tokens"] = 64
        };
        return BuildRequestBody(chat, modelId);
    }

    private static JsonObject ConvertUserMessage(JsonObject msg)
    {
        var content = msg["content"];
        if (content is JsonValue sv && sv.TryGetValue<string>(out var s))
            return new JsonObject { ["role"] = "user", ["content"] = s };

        var parts = new JsonArray();
        if (content is JsonArray arr)
        {
            foreach (var p in arr.OfType<JsonObject>())
            {
                var t = StringValue(p["type"])?.ToLowerInvariant();
                if (t is "text" or "input_text")
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "input_text",
                        ["text"] = StringValue(p["text"]) ?? ""
                    });
                }
                else if (t is "image_url")
                {
                    string? url = null;
                    if (p["image_url"] is JsonObject iuo) url = StringValue(iuo["url"]);
                    else url = StringValue(p["image_url"]);
                    if (!string.IsNullOrEmpty(url))
                        parts.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = url });
                }
            }
        }

        return new JsonObject
        {
            ["role"] = "user",
            ["content"] = parts.Count > 0 ? parts : JsonValue.Create("")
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
                    else if (t == "image_url")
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

    private static string ArgumentsToString(JsonNode? args)
    {
        if (args is null) return "{}";
        if (args is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return args.ToJsonString();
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

    private static void CopyIfPresent(JsonObject from, JsonObject to, string name)
    {
        if (from[name] is JsonValue v)
        {
            if (v.TryGetValue<double>(out _) || v.TryGetValue<int>(out _) || v.TryGetValue<bool>(out _))
                to[name] = v.DeepClone();
        }
    }

    // ------------------------------------------------------------------ stream events

    /// <summary>Reads data: payloads of a Responses API SSE stream as JSON events.</summary>
    public static async IAsyncEnumerable<JsonObject> ReadEventsAsync(Stream stream, int idleTimeoutSeconds,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 16 * 1024, leaveOpen: true);
        while (true)
        {
            string? line;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, idleTimeoutSeconds)));
                try
                {
                    line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("stream idle timeout");
                }
            }
            if (line is null) yield break;

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(':')) continue; // keepalive / PING comments
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) continue; // event: lines etc.
            var data = trimmed.Substring(5).Trim();
            if (data.Length == 0 || data == "[DONE]") continue;

            JsonObject? evt = null;
            try { evt = JsonNode.Parse(data) as JsonObject; }
            catch (JsonException) { /* ignore malformed keepalive fragments */ }
            if (evt is not null) yield return evt;
        }
    }

    // ------------------------------------------------------------------ accumulator

    public sealed class ToolCallState
    {
        public int OutputIndex { get; set; }
        public string ItemId { get; set; } = "";
        public string CallId { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Args { get; } = new();
    }

    public sealed class ResponsesResult
    {
        public bool Completed { get; set; }
        public bool Failed { get; set; }
        public string? Error { get; set; }
        public string? ResponseId { get; set; }
        public string? Status { get; set; }
        public string? IncompleteReason { get; set; }
        public StringBuilder Text { get; } = new();
        public List<ToolCallState> ToolCalls { get; } = new();
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long TotalTokens { get; set; }
        public bool HasUsage { get; set; }

        public string FinishReason =>
            ToolCalls.Count > 0 ? "tool_calls"
            : IncompleteReason is "max_output_tokens" or "length" || Status == "incomplete" ? "length"
            : "stop";
    }

    /// <summary>Applies one Responses API stream event to an accumulator (used for aggregation and probes).</summary>
    public static void ApplyEvent(JsonObject evt, ResponsesResult result)
    {
        var type = StringValue(evt["type"]) ?? "";
        switch (type)
        {
            case "response.output_text.delta":
                if (StringValue(evt["delta"]) is string delta && delta.Length > 0)
                    result.Text.Append(delta);
                break;

            case "response.output_text.done":
                if (result.Text.Length == 0 && StringValue(evt["text"]) is string fullText && fullText.Length > 0)
                    result.Text.Append(fullText);
                break;

            case "response.output_item.added":
                if (evt["item"] is JsonObject added && StringValue(added["type"]) == "function_call")
                    EnsureToolCall(result, added, evt);
                break;

            case "response.function_call_arguments.delta":
            {
                var tc = FindToolCall(result, evt);
                if (tc is not null && StringValue(evt["delta"]) is string argsDelta)
                    tc.Args.Append(argsDelta);
                break;
            }

            case "response.function_call_arguments.done":
            {
                var tc = FindToolCall(result, evt);
                if (tc is not null && StringValue(evt["arguments"]) is string finalArgs)
                {
                    tc.Args.Clear();
                    tc.Args.Append(finalArgs);
                }
                break;
            }

            case "response.output_item.done":
                if (evt["item"] is JsonObject doneItem && StringValue(doneItem["type"]) == "function_call")
                {
                    var tc = EnsureToolCall(result, doneItem, evt);
                    if (tc.Args.Length == 0 && StringValue(doneItem["arguments"]) is string itemArgs)
                        tc.Args.Append(itemArgs);
                }
                break;

            case "response.completed":
                result.Completed = true;
                if (evt["response"] is JsonObject finalResp) ApplyFinalResponse(finalResp, result);
                break;

            case "response.incomplete":
                result.Completed = true;
                if (evt["response"] is JsonObject incompleteResp) ApplyFinalResponse(incompleteResp, result);
                break;

            case "response.failed":
                result.Failed = true;
                result.Error = ExtractErrorFromEvent(evt) ?? "upstream response failed";
                break;

            case "error":
                result.Failed = true;
                result.Error = ExtractErrorFromEvent(evt) ?? "upstream error";
                break;
        }
    }

    private static ToolCallState EnsureToolCall(ResponsesResult result, JsonObject item, JsonObject evt)
    {
        var itemId = StringValue(item["id"]) ?? "";
        var outputIndex = TryInt(evt["output_index"], out var oi) ? oi : -1;
        var tc = result.ToolCalls.FirstOrDefault(x =>
                     itemId.Length > 0 && string.Equals(x.ItemId, itemId, StringComparison.Ordinal))
                 ?? (outputIndex >= 0 ? result.ToolCalls.FirstOrDefault(x => x.OutputIndex == outputIndex) : null);
        if (tc is null)
        {
            tc = new ToolCallState
            {
                OutputIndex = outputIndex >= 0 ? outputIndex : result.ToolCalls.Count,
                ItemId = itemId,
                CallId = StringValue(item["call_id"]) ?? "",
                Name = StringValue(item["name"]) ?? ""
            };
            result.ToolCalls.Add(tc);
        }
        else
        {
            if (tc.CallId.Length == 0) tc.CallId = StringValue(item["call_id"]) ?? "";
            if (tc.Name.Length == 0) tc.Name = StringValue(item["name"]) ?? "";
        }
        return tc;
    }

    private static ToolCallState? FindToolCall(ResponsesResult result, JsonObject evt)
    {
        var itemId = StringValue(evt["item_id"]) ?? "";
        if (itemId.Length > 0)
        {
            var byId = result.ToolCalls.FirstOrDefault(x => string.Equals(x.ItemId, itemId, StringComparison.Ordinal));
            if (byId is not null) return byId;
        }
        if (TryInt(evt["output_index"], out var oi))
        {
            var byOutput = result.ToolCalls.FirstOrDefault(x => x.OutputIndex == oi);
            if (byOutput is not null) return byOutput;
        }
        return result.ToolCalls.Count > 0 ? result.ToolCalls[^1] : null;
    }

    /// <summary>Fills state from the full response object of response.completed / response.incomplete.</summary>
    public static void ApplyFinalResponse(JsonObject resp, ResponsesResult result)
    {
        result.Status = StringValue(resp["status"]);
        if (StringValue(resp["id"]) is string id && id.Length > 0) result.ResponseId = id;

        if (resp["incomplete_details"] is JsonObject inc)
            result.IncompleteReason = StringValue(inc["reason"]);

        if (resp["usage"] is JsonObject usage)
        {
            if (TryLong(usage["input_tokens"], out var inTok) || TryLong(usage["prompt_tokens"], out inTok))
            {
                result.InputTokens = inTok;
                result.HasUsage = true;
            }
            if (TryLong(usage["output_tokens"], out var outTok) || TryLong(usage["completion_tokens"], out outTok))
            {
                result.OutputTokens = outTok;
                result.HasUsage = true;
            }
            if (TryLong(usage["total_tokens"], out var totalTok)) result.TotalTokens = totalTok;
        }

        if (StringValue(resp["status"]) == "failed" && resp["error"] is JsonObject err)
        {
            result.Failed = true;
            result.Error ??= StringValue(err["message"]) ?? StringValue(err["code"]) ?? "upstream response failed";
        }

        // Reconcile from the full output array when incremental deltas were absent.
        if (resp["output"] is not JsonArray output) return;
        foreach (var item in output.OfType<JsonObject>())
        {
            var itemType = StringValue(item["type"]);
            if (itemType == "message")
            {
                if (result.Text.Length == 0 && item["content"] is JsonArray content)
                {
                    foreach (var part in content.OfType<JsonObject>())
                    {
                        if (StringValue(part["type"]) == "output_text" && StringValue(part["text"]) is string text)
                            result.Text.Append(text);
                    }
                }
            }
            else if (itemType == "function_call")
            {
                var tc = EnsureToolCall(result, item, item);
                if (tc.Args.Length == 0 && StringValue(item["arguments"]) is string args)
                    tc.Args.Append(args);
            }
        }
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
        if (evt["type"]?.GetValue<string>() == "response.failed" && evt["response"] is JsonObject resp)
        {
            if (resp["error"] is JsonObject err)
                return StringValue(err["message"]) ?? StringValue(err["code"]) ?? "response failed";
            if (StringValue(resp["status"]) == "failed")
                return resp["incomplete_details"] is JsonObject incDet
                    ? StringValue(incDet["reason"]) ?? "response failed"
                    : "response failed";
        }
        if (evt["error"] is JsonObject errorObj)
            return StringValue(errorObj["message"]) ?? StringValue(errorObj["code"]) ?? StringValue(errorObj["type"]);
        if (evt["error"] is JsonValue ev && ev.TryGetValue<string>(out var es)) return es;
        return StringValue(evt["message"]) ?? StringValue(evt["code"]);
    }

    // ------------------------------------------------------------------ chat completion output

    public static JsonObject BuildChatCompletion(ResponsesResult r, string modelId)
    {
        var message = new JsonObject { ["role"] = "assistant" };
        var text = r.Text.ToString();

        if (r.ToolCalls.Count > 0)
        {
            if (text.Length > 0) message["content"] = text;
            var calls = new JsonArray();
            foreach (var tc in r.ToolCalls)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = string.IsNullOrEmpty(tc.CallId) ? "call_" + Guid.NewGuid().ToString("N")[..16] : tc.CallId,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tc.Name,
                        ["arguments"] = tc.Args.Length > 0 ? tc.Args.ToString() : "{}"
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
            ["id"] = "chatcmpl-" + (string.IsNullOrEmpty(r.ResponseId) ? Guid.NewGuid().ToString("N") : r.ResponseId),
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
            root["usage"] = new JsonObject
            {
                ["prompt_tokens"] = r.InputTokens,
                ["completion_tokens"] = r.OutputTokens,
                ["total_tokens"] = r.TotalTokens > 0 ? r.TotalTokens : r.InputTokens + r.OutputTokens
            };
        return root;
    }
}
