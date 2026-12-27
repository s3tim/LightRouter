using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightRouter.Api;
using LightRouter.Background;
using LightRouter.Configuration;
using LightRouter.Models;
using LightRouter.Providers;

namespace LightRouter.Routing;

/// <summary>
/// Executes a routing plan: sends to the selected model, falls back on retryable failures
/// and streams SSE without ever restarting generation after the first byte reached the client.
/// </summary>
public sealed class ChatDispatcher
{
    private readonly IUpstreamTransport _transport;
    private readonly RoutingEngine _routing;
    private readonly CostFirewall _firewall;
    private readonly RuntimeRegistry _runtime;
    private readonly StatsService _stats;
    private readonly ILogger<ChatDispatcher> _log;

    public ChatDispatcher(IUpstreamTransport transport, RoutingEngine routing, CostFirewall firewall,
        RuntimeRegistry runtime, StatsService stats, ILogger<ChatDispatcher> log)
    {
        _transport = transport;
        _routing = routing;
        _firewall = firewall;
        _runtime = runtime;
        _stats = stats;
        _log = log;
    }

    private sealed record AttemptOutcome(bool Completed, bool Retryable, string Failure, int? Status = null);

    public async Task HandleAsync(HttpContext ctx, JsonObject body, RouterConfig config, ProfileConfig profile,
        string mode, ChatRequirements req, CancellationToken ct)
    {
        _stats.OnRequestReceived();

        var plan = _routing.Build(config, profile, mode, req, _stats.MonthSpend, _stats.ProfileMonthSpend(profile.Id));
        if (plan.ErrorCode is not null)
        {
            _stats.OnRequestBlocked(plan.ErrorMessage ?? plan.ErrorCode);
            await OpenAiErrors.WriteAsync(ctx, plan.ErrorStatus,
                plan.ErrorMessage ?? "No eligible model.", OpenAiErrors.TypeForStatus(plan.ErrorStatus), plan.ErrorCode);
            return;
        }

        var attempts = 0;
        var skippedCooling = 0;
        string lastFailure = "no attempt was made";
        int? lastStatus = null;
        // In chain mode the user configured the exact walk order (model 1 on all
        // accounts, then model 2, ...), so MaxAttempts must not truncate it.
        var candidates = plan.ChainActive
            ? plan.Candidates.ToArray()
            : plan.Candidates.Take(config.Routing.MaxAttempts).ToArray();

        for (int i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            if (ct.IsCancellationRequested)
            {
                _stats.OnRequestCanceled();
                return;
            }

            var conn = config.Connections.FirstOrDefault(c =>
                string.Equals(c.Id, candidate.Model.ConnectionId, StringComparison.OrdinalIgnoreCase));
            if (conn is null) continue;

            // A previous attempt in this very request (or a concurrent one) may have put
            // this connection/model on cooldown — e.g. an account-wide 429 limit. Skip it
            // without spending an attempt so the walk moves straight to the next account
            // (same model) instead of hammering the dead account with more models.
            if (_runtime.IsCooling(conn.Id, candidate.Model.Key, out var coolingRemaining, out var coolingReason))
            {
                skippedCooling++;
                lastFailure = coolingReason ?? $"cooling down {Math.Ceiling(coolingRemaining.TotalSeconds):0}s";
                if (coolingReason is not null && coolingReason.Contains("429", StringComparison.Ordinal))
                    lastStatus = 429;
                else if (coolingReason is not null && coolingReason.Contains("402", StringComparison.Ordinal))
                    lastStatus = 402;
                _log.LogInformation("Skipping {Model}: cooling down {Seconds}s ({Reason}); trying next candidate",
                    candidate.Model.PublicId, Math.Ceiling(coolingRemaining.TotalSeconds), coolingReason);
                continue;
            }

            // Cost firewall is re-evaluated immediately before every send using live spend.
            var liveCost = _firewall.Evaluate(candidate.Model, mode, profile, config.Budget,
                _stats.MonthSpend, _stats.ProfileMonthSpend(profile.Id),
                req.EstimatedPromptTokens, req.MaxOutputTokens);
            if (!liveCost.Allowed)
            {
                lastFailure = liveCost.Reason ?? "cost firewall blocked at send time";
                _stats.AddEvent("warn", "cost_firewall", $"{candidate.Model.PublicId}: {lastFailure}");
                continue;
            }

            if (!_runtime.TryStart(conn.Id, out var lease, out var capacityReason))
            {
                lastFailure = capacityReason ?? "connection unavailable";
                _stats.AddEvent("warn", "capacity", $"{candidate.Model.PublicId}: {lastFailure}");
                continue;
            }

            using (lease)
            {
                attempts++;
                var outcome = await ExecuteAttemptAsync(ctx, candidate, conn, body, config, profile, req, attempts, ct);

                if (outcome.Completed)
                {
                    if (outcome.Failure.Length == 0)
                        _stats.SetLast(candidate.Model.PublicId, TaskClassifier.Tag(req.Category), mode, profile.Id);
                    return;
                }
                if (!outcome.Retryable)
                    return; // terminal error already written

                lastFailure = outcome.Failure;
                if (outcome.Status is not null) lastStatus = outcome.Status;
                if (candidates.Length > i + 1)
                {
                    _stats.OnFallback(candidate.Model.Key, candidates[i + 1].Model.Key, outcome.Failure);
                    _log.LogInformation("Fallback from {From} to {To}: {Reason}",
                        candidate.Model.PublicId, candidates[i + 1].Model.PublicId, outcome.Failure);
                }
            }
        }

        _stats.OnRequestFailed(lastFailure);
        if (ctx.Response.HasStarted) return;

        // All candidates were exhausted. The client must get a LightRouter-owned error
        // stating exactly what was checked: provider text (429 "free-models-per-day",
        // URLs, account details) stays in the local log/stats and is never relayed.
        var status = lastStatus is 429 ? 429 : 502;
        var info = OpenAiErrors.Classify(lastStatus ?? status, lastFailure);
        await OpenAiErrors.WriteAsync(ctx, status,
            OpenAiErrors.RouterExhaustedText(info, candidates.Length, attempts, skippedCooling),
            OpenAiErrors.TypeForStatus(status), info.Code);
    }

    private async Task<AttemptOutcome> ExecuteAttemptAsync(HttpContext ctx, Candidate candidate, ConnectionConfig conn,
        JsonObject originalBody, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, CancellationToken ct)
    {
        var model = candidate.Model;
        var responsesWire = ResponsesWire.IsResponses(conn.WireApi);
        var anthropicWire = AnthropicWire.IsAnthropic(conn.WireApi);
        var payload = responsesWire
            ? JsonSerializer.SerializeToUtf8Bytes(
                ResponsesWire.BuildRequestBody(originalBody, candidate.Model.ModelId,
                    candidate.Model.ContextWindow is not null ? candidate.MaxOutputTokens : null),
                JsonDefaults.Api)
            : anthropicWire
                ? JsonSerializer.SerializeToUtf8Bytes(
                    AnthropicWire.BuildRequestBody(originalBody, candidate.Model.ModelId,
                        candidate.Model.ContextWindow is not null ? candidate.MaxOutputTokens : null,
                        conn.SystemPromptPrefix),
                    JsonDefaults.Api)
                : BuildUpstreamBody(originalBody, candidate, req);
        var url = ProviderUrls.ChatUrl(conn);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(config.Routing.RequestTimeoutSeconds));

        HttpResponseMessage response;
        try
        {
            response = await _transport.SendAsync(conn, HttpMethod.Post, url, payload, cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (OperationCanceledException)
        {
            return Failed(candidate, conn, config, sw,
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: false);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "network error: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorText = await ReadErrorBodyAsync(response, ct);
                var status = (int)response.StatusCode;
                var message = OpenAiErrors.ExtractProviderMessage(errorText, status);
                return await ClassifyHttpFailureAsync(ctx, candidate, conn, config, sw, response, status, message, ct);
            }

            if (responsesWire)
            {
                return req.NeedsStreaming
                    ? await RelayResponsesStreamAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct)
                    : await RelayResponsesAggregateAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct);
            }

            if (anthropicWire)
            {
                return req.NeedsStreaming
                    ? await RelayAnthropicStreamAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct)
                    : await RelayAnthropicAggregateAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct);
            }

            if (req.NeedsStreaming)
            {
                var streamOutcome = await StreamAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct);
                if (streamOutcome.Completed || !streamOutcome.Retryable || streamOutcome.Failure != EmptySseFailure)
                    return streamOutcome;
                // Upstream accepted the stream but sent only [DONE] (no content/tool calls).
                // Some gateways (notably AgentRouter on large prompts) still answer the same
                // request correctly when asked without streaming, so retry this candidate
                // once in non-streaming mode and translate the completion back into SSE.
                response.Dispose();
                return await RetryNonStreamAsSseAsync(ctx, candidate, conn, originalBody, config, profile,
                    req, attemptNumber, ct);
            }

            return await RelayNonStreamAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct);
        }
    }

    private async Task<AttemptOutcome> RelayNonStreamAsync(HttpContext ctx, HttpResponseMessage response,
        Candidate candidate, ConnectionConfig conn, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, System.Diagnostics.Stopwatch sw, CancellationTokenSource cts, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(config.Routing.RequestTimeoutSeconds));
            bytes = await response.Content.ReadAsByteArrayAsync(readCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (OperationCanceledException)
        {
            return Failed(candidate, conn, config, sw,
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: false);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "response read failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        if (bytes.Length == 0)
        {
            return Failed(candidate, conn, config, sw,
                "upstream returned an empty response body", null, connectionLevel: false);
        }

        if (!IsChatCompletion(bytes))
            return Failed(candidate, conn, config, sw,
                "upstream returned an invalid chat completion", null, connectionLevel: false);

        var (tokensIn, tokensOut, hasUsage) = ParseUsage(bytes);
        var cost = hasUsage
            ? candidate.Model.EstimateCost((int)Math.Min(int.MaxValue, tokensIn), (int)Math.Min(int.MaxValue, tokensOut))
            : candidate.EstimatedCost;
        if (candidate.Model.Free == FreeStatus.Free) cost = 0m;

        _runtime.RecordOutcome(conn.Id, candidate.Model.Key, true, sw.Elapsed.TotalMilliseconds, null);
        if (cost is > 0m) _runtime.AddSpend(conn.Id, cost.Value);
        _stats.OnRequestSucceeded(candidate.Model, cost, tokensIn, tokensOut, sw.Elapsed.TotalMilliseconds, false, profile.Id);

        ctx.Response.StatusCode = (int)response.StatusCode;
        ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8";
        AddRouterHeaders(ctx, candidate, attemptNumber, cost);
        await ctx.Response.Body.WriteAsync(bytes, ct);
        return new AttemptOutcome(true, false, "");
    }

    private const string EmptySseFailure = "upstream returned an empty SSE stream";

    private async Task<AttemptOutcome> StreamAsync(HttpContext ctx, HttpResponseMessage response,
        Candidate candidate, ConnectionConfig conn, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, System.Diagnostics.Stopwatch sw, CancellationTokenSource cts, CancellationToken ct)
    {
        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(ct);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "stream open failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        // Buffer only until the stream proves it carries a real event. A 200 SSE body
        // containing just `data: [DONE]` is an empty completion: committing to it would
        // show the user a blank answer and block fallback, so detect it before the first
        // byte reaches the client.
        using var prefetched = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int lineStart = 0;
        bool meaningful = false;
        bool sawDone = false;
        try
        {
            while (!meaningful && !sawDone)
            {
                var n = await ReadWithIdleTimeoutAsync(stream, buffer, config.Routing.StreamIdleTimeoutSeconds, ct);
                if (n <= 0) break;
                prefetched.Write(buffer, 0, n);
                var data = prefetched.ToArray();
                int len = data.Length;
                while (lineStart < len)
                {
                    int nl = Array.IndexOf(data, (byte)'\n', lineStart, len - lineStart);
                    if (nl < 0) break;
                    var line = Encoding.UTF8.GetString(data, lineStart, nl - lineStart).Trim();
                    lineStart = nl + 1;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var payload = line[5..].Trim();
                    if (payload == "[DONE]")
                    {
                        sawDone = true;
                        break;
                    }
                    if (payload.Length > 0)
                    {
                        meaningful = true;
                        break;
                    }
                }
                // Never buffer unboundedly if an upstream sends non-SSE data.
                if (!meaningful && !sawDone && prefetched.Length > 1024 * 1024) meaningful = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "stream failed before first byte: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        if (!meaningful)
        {
            if (sawDone)
                return new AttemptOutcome(false, true, EmptySseFailure);
            return Failed(candidate, conn, config, sw,
                "upstream returned an empty stream", null, connectionLevel: false);
        }

        // First meaningful bytes are about to reach the client: from this point fallback is forbidden.
        cts.CancelAfter(Timeout.InfiniteTimeSpan);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-cache, no-transform";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        AddRouterHeaders(ctx, candidate, attemptNumber, candidate.EstimatedCost);

        long totalBytes = prefetched.Length;
        try
        {
            await ctx.Response.Body.WriteAsync(prefetched.ToArray(), ct);
            await ctx.Response.Body.FlushAsync(ct);

            while (true)
            {
                var n = await ReadWithIdleTimeoutAsync(stream, buffer, config.Routing.StreamIdleTimeoutSeconds, ct);
                if (n <= 0) break;
                totalBytes += n;
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (Exception ex)
        {
            // After commit we must never silently re-generate. Report and close.
            var reason = "stream interrupted: " + OpenAiErrors.Sanitize(ex.Message);
            _runtime.RecordOutcome(conn.Id, candidate.Model.Key, false, sw.Elapsed.TotalMilliseconds, reason);
            _runtime.ApplyCooldown(conn.Id, candidate.Model.Key,
                TimeSpan.FromSeconds(Math.Clamp(config.Routing.ServerErrorCooldownSeconds, 1, config.Routing.MaxCooldownSeconds)),
                reason, connectionLevel: false);
            _stats.OnAttemptFailed(candidate.Model.Key, null, reason);
            _stats.OnRequestFailed(reason);
            await TryWriteStreamErrorAsync(ctx, reason);
            return new AttemptOutcome(true, false, reason);
        }

        long outputTokens = Math.Max(1, totalBytes / 4);
        var cost = candidate.Model.EstimateCost(req.EstimatedPromptTokens, (int)Math.Min(int.MaxValue, outputTokens))
                   ?? candidate.EstimatedCost;
        if (candidate.Model.Free == FreeStatus.Free) cost = 0m;

        _runtime.RecordOutcome(conn.Id, candidate.Model.Key, true, sw.Elapsed.TotalMilliseconds, null);
        if (cost is > 0m) _runtime.AddSpend(conn.Id, cost.Value);
        _stats.OnRequestSucceeded(candidate.Model, cost, req.EstimatedPromptTokens, outputTokens,
            sw.Elapsed.TotalMilliseconds, true, profile.Id);
        return new AttemptOutcome(true, false, "");
    }

    /// <summary>Retries the same chat-wire candidate without streaming after it produced an
    /// empty SSE stream, then relays the resulting JSON completion as SSE to the client.</summary>
    private async Task<AttemptOutcome> RetryNonStreamAsSseAsync(HttpContext ctx, Candidate candidate,
        ConnectionConfig conn, JsonObject originalBody, RouterConfig config, ProfileConfig profile,
        ChatRequirements req, int attemptNumber, CancellationToken ct)
    {
        var payload = BuildUpstreamBody(originalBody, candidate, req, forceNonStream: true);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(config.Routing.RequestTimeoutSeconds));
        HttpResponseMessage response;
        try
        {
            response = await _transport.SendAsync(conn, HttpMethod.Post, ProviderUrls.ChatUrl(conn), payload, cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (OperationCanceledException)
        {
            return Failed(candidate, conn, config, sw,
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: false);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "network error: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorText = await ReadErrorBodyAsync(response, ct);
                var status = (int)response.StatusCode;
                var message = OpenAiErrors.ExtractProviderMessage(errorText, status);
                return await ClassifyHttpFailureAsync(ctx, candidate, conn, config, sw, response, status, message, ct);
            }
            return await RelayNonStreamAsSseAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct);
        }
    }

    private async Task<AttemptOutcome> RelayNonStreamAsSseAsync(HttpContext ctx, HttpResponseMessage response,
        Candidate candidate, ConnectionConfig conn, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, System.Diagnostics.Stopwatch sw, CancellationTokenSource cts, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(config.Routing.RequestTimeoutSeconds));
            bytes = await response.Content.ReadAsByteArrayAsync(readCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (OperationCanceledException)
        {
            return Failed(candidate, conn, config, sw,
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: false);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "response read failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        if (bytes.Length == 0)
            return Failed(candidate, conn, config, sw, "upstream returned an empty response body", null, connectionLevel: false);
        if (!IsChatCompletion(bytes))
            return Failed(candidate, conn, config, sw, "upstream returned an invalid chat completion", null, connectionLevel: false);

        JsonObject root;
        try
        {
            root = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException)
        {
            return Failed(candidate, conn, config, sw, "upstream returned an invalid chat completion", null, connectionLevel: false);
        }
        var choice = root["choices"]![0]!.AsObject();
        var message = choice["message"]!.AsObject();

        var id = Str(root, "id");
        if (id.Length == 0) id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (root["created"] is JsonValue cv && cv.TryGetValue<long>(out var createdValue)) created = createdValue;
        var modelId = candidate.Model.ModelId;
        var finishReason = Str(choice, "finish_reason");
        if (finishReason.Length == 0) finishReason = "stop";
        JsonObject? usage = root["usage"] is JsonObject u ? u.DeepClone().AsObject() : null;

        cts.CancelAfter(Timeout.InfiniteTimeSpan);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-cache, no-transform";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        AddRouterHeaders(ctx, candidate, attemptNumber, candidate.EstimatedCost);

        try
        {
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                new JsonObject { ["role"] = "assistant", ["content"] = "" }, null, null), ct);

            var reasoning = message["reasoning_content"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : "";
            if (reasoning.Length > 0)
                await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                    new JsonObject { ["reasoning_content"] = reasoning }, null, null), ct);

            var content = "";
            if (message["content"] is JsonValue contentValue && contentValue.TryGetValue<string>(out var cs))
                content = cs;
            else if (message["content"] is JsonArray contentParts)
            {
                var sb = new StringBuilder();
                foreach (var part in contentParts.OfType<JsonObject>())
                    if (part["text"] is JsonValue tv && tv.TryGetValue<string>(out var ts)) sb.Append(ts);
                content = sb.ToString();
            }
            if (content.Length > 0)
                await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                    new JsonObject { ["content"] = content }, null, null), ct);

            long outputChars = content.Length + reasoning.Length;
            if (message["tool_calls"] is JsonArray toolCalls)
            {
                for (int i = 0; i < toolCalls.Count; i++)
                {
                    if (toolCalls[i] is not JsonObject tc) continue;
                    var fn = tc["function"] as JsonObject;
                    var callId = Str(tc, "id");
                    if (callId.Length == 0) callId = "call_" + Guid.NewGuid().ToString("N")[..16];
                    var name = fn is null ? "" : Str(fn, "name");
                    var args = "";
                    if (fn?["arguments"] is JsonValue av && av.TryGetValue<string>(out var astr)) args = astr;
                    else if (fn?["arguments"] is JsonNode argsNode) args = argsNode.ToJsonString();
                    outputChars += name.Length + args.Length;
                    await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject
                    {
                        ["tool_calls"] = new JsonArray(new JsonObject
                        {
                            ["index"] = i,
                            ["id"] = callId,
                            ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = "" }
                        })
                    }, null, null), ct);
                    if (args.Length > 0)
                        await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject
                        {
                            ["tool_calls"] = new JsonArray(new JsonObject
                            {
                                ["index"] = i,
                                ["function"] = new JsonObject { ["arguments"] = args }
                            })
                        }, null, null), ct);
                }
            }

            await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject(), finishReason, usage), ct);
            await ctx.Response.WriteAsync("data: [DONE]\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);

            var (tokensIn, tokensOut, hasUsage) = ParseUsage(bytes);
            if (!hasUsage)
            {
                tokensIn = req.EstimatedPromptTokens;
                tokensOut = Math.Max(1, outputChars / 4);
            }
            var cost = candidate.Model.EstimateCost((int)Math.Min(int.MaxValue, tokensIn), (int)Math.Min(int.MaxValue, tokensOut))
                       ?? candidate.EstimatedCost;
            if (candidate.Model.Free == FreeStatus.Free) cost = 0m;
            _runtime.RecordOutcome(conn.Id, candidate.Model.Key, true, sw.Elapsed.TotalMilliseconds, null);
            if (cost is > 0m) _runtime.AddSpend(conn.Id, cost.Value);
            _stats.OnRequestSucceeded(candidate.Model, cost, tokensIn, tokensOut, sw.Elapsed.TotalMilliseconds, true, profile.Id);
            return new AttemptOutcome(true, false, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (Exception ex)
        {
            var reason = "stream interrupted: " + OpenAiErrors.Sanitize(ex.Message);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }
    }

    private static long EstimateResponsesOutputTokens(ResponsesWire.ResponsesResult result)
    {
        long chars = result.Text.Length;
        foreach (var tc in result.ToolCalls) chars += tc.Args.Length + tc.Name.Length;
        return Math.Max(1, chars / 4);
    }

    private static long EstimateAnthropicOutputTokens(AnthropicWire.AnthropicResult result)
    {
        long chars = result.Text.Length;
        foreach (var tc in result.ToolCalls) chars += tc.Args.Length + tc.Name.Length;
        return Math.Max(1, chars / 4);
    }

    /// <summary>Non-streaming client with a Responses-API upstream: aggregate the mandatory
    /// upstream SSE stream into one OpenAI chat.completion JSON object.</summary>
    private async Task<AttemptOutcome> RelayResponsesAggregateAsync(HttpContext ctx, HttpResponseMessage response,
        Candidate candidate, ConnectionConfig conn, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, System.Diagnostics.Stopwatch sw, CancellationTokenSource cts, CancellationToken ct)
    {
        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (OperationCanceledException)
        {
            return Failed(candidate, conn, config, sw,
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: false);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "stream open failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        var acc = new ResponsesWire.ResponsesResult();
        try
        {
            await using (stream)
            {
                await foreach (var evt in ResponsesWire.ReadEventsAsync(stream, config.Routing.StreamIdleTimeoutSeconds,
                                   cts.Token))
                {
                    ResponsesWire.ApplyEvent(evt, acc);
                    if (acc.Completed || acc.Failed) break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (OperationCanceledException)
        {
            return Failed(candidate, conn, config, sw,
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: false);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "response read failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        if (acc.Failed || !acc.Completed)
        {
            var reason = acc.Failed
                ? "upstream response failed: " + OpenAiErrors.Sanitize(acc.Error ?? "error")
                : "upstream stream ended before completion";
            return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
        }

        long tokensIn = acc.InputTokens, tokensOut = acc.OutputTokens;
        if (!acc.HasUsage)
        {
            tokensIn = req.EstimatedPromptTokens;
            tokensOut = EstimateResponsesOutputTokens(acc);
            acc.InputTokens = tokensIn;
            acc.OutputTokens = tokensOut;
            acc.TotalTokens = tokensIn + tokensOut;
            acc.HasUsage = true;
        }

        var cost = candidate.Model.EstimateCost((int)Math.Min(int.MaxValue, tokensIn), (int)Math.Min(int.MaxValue, tokensOut))
                   ?? candidate.EstimatedCost;
        if (candidate.Model.Free == FreeStatus.Free) cost = 0m;

        _runtime.RecordOutcome(conn.Id, candidate.Model.Key, true, sw.Elapsed.TotalMilliseconds, null);
        if (cost is > 0m) _runtime.AddSpend(conn.Id, cost.Value);
        _stats.OnRequestSucceeded(candidate.Model, cost, tokensIn, tokensOut, sw.Elapsed.TotalMilliseconds, false, profile.Id);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            ResponsesWire.BuildChatCompletion(acc, candidate.Model.ModelId), JsonDefaults.Api);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        AddRouterHeaders(ctx, candidate, attemptNumber, cost);
        await ctx.Response.Body.WriteAsync(bytes, ct);
        return new AttemptOutcome(true, false, "");
    }

    /// <summary>Streaming client with a Responses-API upstream: translate Responses SSE events
    /// into OpenAI chat.completion.chunk SSE events. Fallback is still possible until the first
    /// translated fragment reaches the client.</summary>
    private async Task<AttemptOutcome> RelayResponsesStreamAsync(HttpContext ctx, HttpResponseMessage response,
        Candidate candidate, ConnectionConfig conn, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, System.Diagnostics.Stopwatch sw, CancellationTokenSource cts, CancellationToken ct)
    {
        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(ct);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "stream open failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        var acc = new ResponsesWire.ResponsesResult();
        var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var modelId = candidate.Model.ModelId;
        var started = false;
        var sawText = false;
        var terminal = false;
        string? terminalError = null;
        JsonObject? finalResponse = null;
        var emittedTools = new HashSet<int>();
        var toolIndexByItemId = new Dictionary<string, int>(StringComparer.Ordinal);

        async Task StartAsync()
        {
            if (started) return;
            started = true;
            // First bytes are about to reach the client: from this point fallback is forbidden.
            cts.CancelAfter(Timeout.InfiniteTimeSpan);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-cache, no-transform";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            AddRouterHeaders(ctx, candidate, attemptNumber, candidate.EstimatedCost);
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                new JsonObject { ["role"] = "assistant", ["content"] = "" }, null, null), ct);
        }

        int ToolIndexFor(string itemId, int? outputIndex)
        {
            if (itemId.Length > 0 && toolIndexByItemId.TryGetValue(itemId, out var byId)) return byId;
            if (outputIndex is int oi)
            {
                for (int i = 0; i < acc.ToolCalls.Count; i++)
                    if (acc.ToolCalls[i].OutputIndex == oi) return i;
            }
            return acc.ToolCalls.Count > 0 ? acc.ToolCalls.Count - 1 : -1;
        }

        async Task AnnounceToolAsync(int idx)
        {
            if (!emittedTools.Add(idx)) return;
            var tc = acc.ToolCalls[idx];
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = idx,
                    ["id"] = tc.CallId.Length > 0 ? tc.CallId : tc.ItemId,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = tc.Name, ["arguments"] = "" }
                })
            }, null, null), ct);
        }

        async Task EmitToolArgsAsync(int idx, string delta)
        {
            if (delta.Length == 0) return;
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = idx,
                    ["function"] = new JsonObject { ["arguments"] = delta }
                })
            }, null, null), ct);
        }

        try
        {
            await using (stream)
            {
                await foreach (var evt in ResponsesWire.ReadEventsAsync(stream, config.Routing.StreamIdleTimeoutSeconds, ct))
                {
                    var type = Str(evt, "type");
                    switch (type)
                    {
                        case "response.output_text.delta":
                        {
                            var delta = Str(evt, "delta");
                            if (delta.Length == 0) break;
                            await StartAsync();
                            sawText = true;
                            acc.Text.Append(delta);
                            await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                                new JsonObject { ["content"] = delta }, null, null), ct);
                            break;
                        }
                        case "response.output_text.done":
                        {
                            var fullText = Str(evt, "text");
                            if (!sawText && fullText.Length > 0)
                            {
                                await StartAsync();
                                sawText = true;
                                acc.Text.Append(fullText);
                                await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                                    new JsonObject { ["content"] = fullText }, null, null), ct);
                            }
                            break;
                        }
                        case "response.output_item.added":
                        {
                            if (evt["item"] is not JsonObject item || Str(item, "type") != "function_call") break;
                            var itemId = Str(item, "id");
                            var outputIndex = IntOf(evt, "output_index") ?? acc.ToolCalls.Count;
                            var existing = acc.ToolCalls.FindIndex(x =>
                                (itemId.Length > 0 && x.ItemId == itemId) || x.OutputIndex == outputIndex);
                            if (existing >= 0) break;
                            await StartAsync();
                            var idx = acc.ToolCalls.Count;
                            acc.ToolCalls.Add(new ResponsesWire.ToolCallState
                            {
                                OutputIndex = outputIndex,
                                ItemId = itemId,
                                CallId = Str(item, "call_id"),
                                Name = Str(item, "name")
                            });
                            if (itemId.Length > 0) toolIndexByItemId[itemId] = idx;
                            await AnnounceToolAsync(idx);
                            break;
                        }
                        case "response.function_call_arguments.delta":
                        {
                            var delta = Str(evt, "delta");
                            if (delta.Length == 0) break;
                            var idx = ToolIndexFor(Str(evt, "item_id"), IntOf(evt, "output_index"));
                            if (idx < 0) break;
                            await StartAsync();
                            await AnnounceToolAsync(idx);
                            acc.ToolCalls[idx].Args.Append(delta);
                            await EmitToolArgsAsync(idx, delta);
                            break;
                        }
                        case "response.output_item.done":
                        {
                            if (evt["item"] is not JsonObject item || Str(item, "type") != "function_call") break;
                            var idx = ToolIndexFor(Str(item, "id"), IntOf(evt, "output_index"));
                            if (idx < 0) break;
                            await StartAsync();
                            var tc = acc.ToolCalls[idx];
                            if (tc.CallId.Length == 0) tc.CallId = Str(item, "call_id");
                            if (tc.Name.Length == 0) tc.Name = Str(item, "name");
                            if (tc.Args.Length == 0)
                            {
                                var fullArgs = Str(item, "arguments");
                                if (fullArgs.Length > 0)
                                {
                                    await AnnounceToolAsync(idx);
                                    tc.Args.Append(fullArgs);
                                    await EmitToolArgsAsync(idx, fullArgs);
                                }
                            }
                            break;
                        }
                        case "response.completed":
                        case "response.incomplete":
                            terminal = true;
                            if (evt["response"] is JsonObject resp) finalResponse = resp;
                            break;
                        case "response.failed":
                        case "error":
                            terminal = true;
                            terminalError = ResponsesWire.ExtractErrorFromEvent(evt) ?? "upstream error";
                            break;
                    }
                    if (terminal) break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (Exception ex)
        {
            var reason = "stream failed: " + OpenAiErrors.Sanitize(ex.Message);
            if (!started)
                return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }

        if (terminalError is not null)
        {
            var reason = "upstream response failed: " + OpenAiErrors.Sanitize(terminalError);
            if (!started)
                return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }
        if (!terminal)
        {
            const string reason = "upstream stream ended before completion";
            if (!started)
                return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }

        if (finalResponse is not null)
        {
            ResponsesWire.ApplyFinalResponse(finalResponse, acc);
            if (acc.Failed)
            {
                var reason = "upstream response failed: " + OpenAiErrors.Sanitize(acc.Error ?? "error");
                if (!started)
                    return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
                return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
            }
        }

        try
        {
            await StartAsync();
            if (!sawText && acc.Text.Length > 0)
            {
                sawText = true;
                await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                    new JsonObject { ["content"] = acc.Text.ToString() }, null, null), ct);
            }
            for (int i = 0; i < acc.ToolCalls.Count; i++)
            {
                if (emittedTools.Contains(i)) continue;
                await AnnounceToolAsync(i);
                var tc = acc.ToolCalls[i];
                if (tc.Args.Length > 0) await EmitToolArgsAsync(i, tc.Args.ToString());
            }

            long tokensIn = acc.InputTokens, tokensOut = acc.OutputTokens;
            var hasUsage = acc.HasUsage;
            if (!hasUsage)
            {
                tokensIn = req.EstimatedPromptTokens;
                tokensOut = EstimateResponsesOutputTokens(acc);
            }
            JsonObject? usage = null;
            if (hasUsage)
            {
                usage = new JsonObject
                {
                    ["prompt_tokens"] = tokensIn,
                    ["completion_tokens"] = tokensOut,
                    ["total_tokens"] = acc.TotalTokens > 0 ? acc.TotalTokens : tokensIn + tokensOut
                };
            }
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject(), acc.FinishReason, usage), ct);
            await ctx.Response.WriteAsync("data: [DONE]\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);

            var cost = candidate.Model.EstimateCost((int)Math.Min(int.MaxValue, tokensIn), (int)Math.Min(int.MaxValue, tokensOut))
                       ?? candidate.EstimatedCost;
            if (candidate.Model.Free == FreeStatus.Free) cost = 0m;
            _runtime.RecordOutcome(conn.Id, candidate.Model.Key, true, sw.Elapsed.TotalMilliseconds, null);
            if (cost is > 0m) _runtime.AddSpend(conn.Id, cost.Value);
            _stats.OnRequestSucceeded(candidate.Model, cost, tokensIn, tokensOut,
                sw.Elapsed.TotalMilliseconds, true, profile.Id);
            return new AttemptOutcome(true, false, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (Exception ex)
        {
            var reason = "stream interrupted: " + OpenAiErrors.Sanitize(ex.Message);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }
    }

    /// <summary>Non-streaming client with an Anthropic Messages upstream: aggregate the
    /// upstream SSE stream (or a plain JSON response) into one OpenAI chat.completion JSON.</summary>
    private async Task<AttemptOutcome> RelayAnthropicAggregateAsync(HttpContext ctx, HttpResponseMessage response,
        Candidate candidate, ConnectionConfig conn, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, System.Diagnostics.Stopwatch sw, CancellationTokenSource cts, CancellationToken ct)
    {
        byte[] raw;
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(config.Routing.RequestTimeoutSeconds));
            raw = await response.Content.ReadAsByteArrayAsync(readCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (OperationCanceledException)
        {
            return Failed(candidate, conn, config, sw,
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: false);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "response read failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        if (raw.Length == 0)
            return Failed(candidate, conn, config, sw,
                "upstream returned an empty response body", null, connectionLevel: false);

        var acc = new AnthropicWire.AnthropicResult();
        var textBody = Encoding.UTF8.GetString(raw).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (textBody.StartsWith('{'))
        {
            JsonObject? root = null;
            try { root = JsonNode.Parse(textBody) as JsonObject; }
            catch (JsonException) { }
            if (root is null)
                return Failed(candidate, conn, config, sw,
                    "upstream returned an invalid response", null, connectionLevel: false);
            if (Str(root, "type") == "error" || root["error"] is not null)
            {
                acc.Failed = true;
                acc.Error = AnthropicWire.ExtractErrorFromEvent(root) ?? "upstream error";
            }
            else
            {
                AnthropicWire.ApplyMessage(root, acc);
                acc.Completed = true;
            }
        }
        else
        {
            try
            {
                using var ms = new MemoryStream(raw);
                await foreach (var evt in AnthropicWire.ReadEventsAsync(ms, config.Routing.StreamIdleTimeoutSeconds,
                                   cts.Token))
                {
                    AnthropicWire.ApplyEvent(evt, acc);
                    if (acc.Completed || acc.Failed) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _stats.OnRequestCanceled();
                return new AttemptOutcome(true, false, "client canceled");
            }
            catch (Exception ex)
            {
                return Failed(candidate, conn, config, sw,
                    "response read failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
            }
        }

        if (acc.Failed || !acc.Completed)
        {
            var reason = acc.Failed
                ? "upstream response failed: " + OpenAiErrors.Sanitize(acc.Error ?? "error")
                : "upstream stream ended before completion";
            return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
        }

        long tokensIn = acc.HasUsage ? acc.PromptTokens : req.EstimatedPromptTokens;
        long tokensOut = acc.HasUsage ? acc.OutputTokens : EstimateAnthropicOutputTokens(acc);
        if (!acc.HasUsage)
        {
            acc.InputTokens = tokensIn;
            acc.OutputTokens = tokensOut;
            acc.HasUsage = true;
        }

        var cost = candidate.Model.EstimateCost((int)Math.Min(int.MaxValue, tokensIn), (int)Math.Min(int.MaxValue, tokensOut))
                   ?? candidate.EstimatedCost;
        if (candidate.Model.Free == FreeStatus.Free) cost = 0m;

        _runtime.RecordOutcome(conn.Id, candidate.Model.Key, true, sw.Elapsed.TotalMilliseconds, null);
        if (cost is > 0m) _runtime.AddSpend(conn.Id, cost.Value);
        _stats.OnRequestSucceeded(candidate.Model, cost, tokensIn, tokensOut, sw.Elapsed.TotalMilliseconds, false, profile.Id);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            AnthropicWire.BuildChatCompletion(acc, candidate.Model.ModelId), JsonDefaults.Api);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        AddRouterHeaders(ctx, candidate, attemptNumber, cost);
        await ctx.Response.Body.WriteAsync(bytes, ct);
        return new AttemptOutcome(true, false, "");
    }

    /// <summary>Streaming client with an Anthropic Messages upstream: translate Anthropic SSE
    /// events into OpenAI chat.completion.chunk SSE events. Fallback is still possible until the
    /// first translated fragment reaches the client.</summary>
    private async Task<AttemptOutcome> RelayAnthropicStreamAsync(HttpContext ctx, HttpResponseMessage response,
        Candidate candidate, ConnectionConfig conn, RouterConfig config, ProfileConfig profile, ChatRequirements req,
        int attemptNumber, System.Diagnostics.Stopwatch sw, CancellationTokenSource cts, CancellationToken ct)
    {
        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(ct);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "stream open failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: false);
        }

        var acc = new AnthropicWire.AnthropicResult();
        var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var modelId = candidate.Model.ModelId;
        var started = false;
        var sawText = false;
        var terminal = false;
        string? terminalError = null;
        var emittedTools = new HashSet<int>();
        var blockToTool = new Dictionary<int, int>();

        async Task StartAsync()
        {
            if (started) return;
            started = true;
            // First bytes are about to reach the client: from this point fallback is forbidden.
            cts.CancelAfter(Timeout.InfiniteTimeSpan);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-cache, no-transform";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            AddRouterHeaders(ctx, candidate, attemptNumber, candidate.EstimatedCost);
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                new JsonObject { ["role"] = "assistant", ["content"] = "" }, null, null), ct);
        }

        async Task AnnounceToolAsync(int idx)
        {
            if (!emittedTools.Add(idx)) return;
            var tc = acc.ToolCalls[idx];
            var callId = tc.Id.Length > 0 ? tc.Id : "call_" + Guid.NewGuid().ToString("N")[..16];
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = idx,
                    ["id"] = callId,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = tc.Name, ["arguments"] = "" }
                })
            }, null, null), ct);
        }

        async Task EmitToolArgsAsync(int idx, string delta)
        {
            if (delta.Length == 0) return;
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = idx,
                    ["function"] = new JsonObject { ["arguments"] = delta }
                })
            }, null, null), ct);
        }

        try
        {
            await using (stream)
            {
                await foreach (var evt in AnthropicWire.ReadEventsAsync(stream, config.Routing.StreamIdleTimeoutSeconds, ct))
                {
                    var type = Str(evt, "type");
                    AnthropicWire.ApplyEvent(evt, acc);
                    switch (type)
                    {
                        case "message_start":
                            if (!string.IsNullOrEmpty(acc.MessageId))
                                id = "chatcmpl-" + acc.MessageId;
                            break;
                        case "content_block_start":
                        {
                            if (evt["content_block"] is not JsonObject block) break;
                            var blockType = Str(block, "type");
                            var blockIndex = IntOf(evt, "index") ?? 0;
                            if (blockType == "text")
                            {
                                var text = Str(block, "text");
                                if (text.Length == 0) break;
                                await StartAsync();
                                sawText = true;
                                await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                                    new JsonObject { ["content"] = text }, null, null), ct);
                            }
                            else if (blockType == "tool_use")
                            {
                                var idx = acc.ToolCalls.Count - 1;
                                if (idx < 0) break;
                                blockToTool[blockIndex] = idx;
                                await StartAsync();
                                await AnnounceToolAsync(idx);
                            }
                            break;
                        }
                        case "content_block_delta":
                        {
                            if (evt["delta"] is not JsonObject delta) break;
                            var deltaType = Str(delta, "type");
                            if (deltaType == "text_delta")
                            {
                                var text = Str(delta, "text");
                                if (text.Length == 0) break;
                                await StartAsync();
                                sawText = true;
                                await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                                    new JsonObject { ["content"] = text }, null, null), ct);
                            }
                            else if (deltaType == "input_json_delta")
                            {
                                var partial = Str(delta, "partial_json");
                                if (partial.Length == 0) break;
                                var blockIndex = IntOf(evt, "index") ?? -1;
                                if (!blockToTool.TryGetValue(blockIndex, out var idx))
                                    idx = acc.ToolCalls.Count - 1;
                                if (idx < 0) break;
                                await StartAsync();
                                await AnnounceToolAsync(idx);
                                await EmitToolArgsAsync(idx, partial);
                            }
                            break;
                        }
                        case "content_block_stop":
                        {
                            var blockIndex = IntOf(evt, "index") ?? -1;
                            if (!blockToTool.TryGetValue(blockIndex, out var idx)) break;
                            var tc = acc.ToolCalls[idx];
                            if (tc.Args.Length == 0)
                            {
                                var args = !string.IsNullOrEmpty(tc.InitialInput) ? tc.InitialInput! : "{}";
                                await StartAsync();
                                await AnnounceToolAsync(idx);
                                await EmitToolArgsAsync(idx, args);
                            }
                            break;
                        }
                        case "message_stop":
                            terminal = true;
                            break;
                        case "error":
                            terminal = true;
                            terminalError = AnthropicWire.ExtractErrorFromEvent(evt) ?? "upstream error";
                            break;
                    }
                    if (terminal) break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (Exception ex)
        {
            var reason = "stream failed: " + OpenAiErrors.Sanitize(ex.Message);
            if (!started)
                return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }

        if (terminalError is not null)
        {
            var reason = "upstream response failed: " + OpenAiErrors.Sanitize(terminalError);
            if (!started)
                return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }
        if (!terminal)
        {
            const string reason = "upstream stream ended before completion";
            if (!started)
                return Failed(candidate, conn, config, sw, reason, null, connectionLevel: false);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }

        try
        {
            await StartAsync();
            if (!sawText && acc.Text.Length > 0)
            {
                sawText = true;
                await WriteSseAsync(ctx, BuildChunk(id, created, modelId,
                    new JsonObject { ["content"] = acc.Text.ToString() }, null, null), ct);
            }
            for (int i = 0; i < acc.ToolCalls.Count; i++)
            {
                if (emittedTools.Contains(i)) continue;
                await AnnounceToolAsync(i);
                var tc = acc.ToolCalls[i];
                var args = tc.Args.Length > 0 ? tc.Args.ToString() : (tc.InitialInput ?? "{}");
                await EmitToolArgsAsync(i, args);
            }

            long tokensIn = acc.HasUsage ? acc.PromptTokens : req.EstimatedPromptTokens;
            long tokensOut = acc.HasUsage ? acc.OutputTokens : EstimateAnthropicOutputTokens(acc);
            JsonObject? usage = null;
            if (acc.HasUsage)
            {
                usage = new JsonObject
                {
                    ["prompt_tokens"] = tokensIn,
                    ["completion_tokens"] = tokensOut,
                    ["total_tokens"] = tokensIn + tokensOut
                };
            }
            await WriteSseAsync(ctx, BuildChunk(id, created, modelId, new JsonObject(), acc.FinishReason, usage), ct);
            await ctx.Response.WriteAsync("data: [DONE]\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);

            var cost = candidate.Model.EstimateCost((int)Math.Min(int.MaxValue, tokensIn), (int)Math.Min(int.MaxValue, tokensOut))
                       ?? candidate.EstimatedCost;
            if (candidate.Model.Free == FreeStatus.Free) cost = 0m;
            _runtime.RecordOutcome(conn.Id, candidate.Model.Key, true, sw.Elapsed.TotalMilliseconds, null);
            if (cost is > 0m) _runtime.AddSpend(conn.Id, cost.Value);
            _stats.OnRequestSucceeded(candidate.Model, cost, tokensIn, tokensOut,
                sw.Elapsed.TotalMilliseconds, true, profile.Id);
            return new AttemptOutcome(true, false, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _stats.OnRequestCanceled();
            return new AttemptOutcome(true, false, "client canceled");
        }
        catch (Exception ex)
        {
            var reason = "stream interrupted: " + OpenAiErrors.Sanitize(ex.Message);
            return await FailCommittedStreamAsync(ctx, candidate, conn, config, sw, reason);
        }
    }

    private async Task<AttemptOutcome> FailCommittedStreamAsync(HttpContext ctx, Candidate candidate,
        ConnectionConfig conn, RouterConfig config, System.Diagnostics.Stopwatch sw, string reason)
    {
        _runtime.RecordOutcome(conn.Id, candidate.Model.Key, false, sw.Elapsed.TotalMilliseconds, reason);
        _runtime.ApplyCooldown(conn.Id, candidate.Model.Key,
            TimeSpan.FromSeconds(Math.Clamp(config.Routing.ServerErrorCooldownSeconds, 1, config.Routing.MaxCooldownSeconds)),
            reason, connectionLevel: false);
        _stats.OnAttemptFailed(candidate.Model.Key, null, reason);
        _stats.OnRequestFailed(reason);
        await TryWriteStreamErrorAsync(ctx, reason);
        return new AttemptOutcome(true, false, reason);
    }

    private static async Task WriteSseAsync(HttpContext ctx, JsonObject chunk, CancellationToken ct)
    {
        await ctx.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private static JsonObject BuildChunk(string id, long created, string model, JsonObject delta,
        string? finishReason, JsonObject? usage)
    {
        var chunk = new JsonObject
        {
            ["id"] = id,
            ["object"] = "chat.completion.chunk",
            ["created"] = created,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["delta"] = delta,
                ["finish_reason"] = finishReason is null ? null : JsonValue.Create(finishReason)
            })
        };
        if (usage is not null) chunk["usage"] = usage;
        return chunk;
    }

    private static string Str(JsonObject obj, string name) =>
        obj[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static int? IntOf(JsonObject obj, string name)
    {
        if (obj[name] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        return null;
    }

    private async Task<AttemptOutcome> ClassifyHttpFailureAsync(HttpContext ctx, Candidate candidate,
        ConnectionConfig conn, RouterConfig config, System.Diagnostics.Stopwatch sw,
        HttpResponseMessage response, int status, string message, CancellationToken ct)
    {
        bool isPayment = status == 402;
        bool isAuth = status is 401 or 403;
        // A per-model balance exhaustion (OpenMinds: "Your gpt-6-astra balance is used
        // up; using gpt-6.1-sol adds to it.") arrives as 403 but is specific to that
        // model: cool only the model so sibling models on the same key stay usable.
        bool isModelBalance = isAuth && OpenAiErrors.IsModelBalanceExhausted(message);
        bool isRate = status == 429;
        bool isServer = status is 408 or 425 or 500 or 502 or 503 or 504 or 529;
        bool isModelIssue = (status is 404 or 400) && message.Contains("model", StringComparison.OrdinalIgnoreCase);
        bool retryable = isPayment || isAuth || isRate || isServer || isModelIssue;

        if (!retryable)
        {
            var reason = $"HTTP {status}: {message}";
            _stats.OnAttemptFailed(candidate.Model.Key, status, reason);
            if (ctx.Response.HasStarted) return new AttemptOutcome(true, false, reason, status);

            var mapped = status is >= 400 and < 500 ? status : 502;
            var info = OpenAiErrors.Classify(status, message);
            await OpenAiErrors.WriteAsync(ctx, mapped, OpenAiErrors.RouterText(info), OpenAiErrors.TypeForStatus(mapped),
                info.Code);
            return new AttemptOutcome(false, false, reason, status);
        }

        int cooldownSeconds;
        bool connectionLevel = (isAuth && !isModelBalance) || isPayment;
        bool dailyFreeQuota = false;
        if (isRate)
        {
            cooldownSeconds = (int)Math.Ceiling(ReadRetryAfter(response)?.TotalSeconds ?? conn.Limits.CooldownSeconds);
            if (cooldownSeconds <= 0) cooldownSeconds = config.Routing.DefaultCooldownSeconds;
            // A large retry-after usually means an account-level limit.
            if (cooldownSeconds > 120) connectionLevel = true;
            if (OpenAiErrors.Classify(status, message).Code == "limit_exceeded")
            {
                if (OpenAiErrors.IsDailyFreeQuota(message))
                {
                    // OpenRouter's "free-models-per-day" is account-wide for free variants,
                    // but exempt endpoints (openrouter/free) keep working. Cool only the free
                    // models and for the whole day: retrying them every 60s is pure waste.
                    dailyFreeQuota = true;
                    connectionLevel = false;
                    cooldownSeconds = config.Routing.MaxCooldownSeconds;
                }
                else
                {
                    // "Free usage limit reached", quota exhausted, billing: the whole account
                    // is unusable, so switch accounts instead of walking all of its models.
                    connectionLevel = true;
                    cooldownSeconds = Math.Max(cooldownSeconds, config.Routing.AuthCooldownSeconds);
                }
            }
        }
        else if (isPayment || isAuth)
        {
            cooldownSeconds = config.Routing.AuthCooldownSeconds;
        }
        else if (isModelIssue)
        {
            cooldownSeconds = config.Routing.DefaultCooldownSeconds * 5;
            connectionLevel = false;
        }
        else
        {
            cooldownSeconds = (int)Math.Ceiling(ReadRetryAfter(response)?.TotalSeconds ?? config.Routing.ServerErrorCooldownSeconds);
            if (cooldownSeconds <= 0) cooldownSeconds = config.Routing.ServerErrorCooldownSeconds;
        }

        cooldownSeconds = Math.Clamp(cooldownSeconds, 1, config.Routing.MaxCooldownSeconds);
        var reasonText = $"HTTP {status}: {message}";
        var cooldown = TimeSpan.FromSeconds(cooldownSeconds);
        _runtime.ApplyCooldown(conn.Id, candidate.Model.Key, cooldown, reasonText, connectionLevel);
        if (dailyFreeQuota) _runtime.ApplyFreeQuotaCooldown(conn.Id, cooldown, reasonText);
        _runtime.RecordOutcome(conn.Id, candidate.Model.Key, false, sw.Elapsed.TotalMilliseconds, reasonText);
        _stats.OnAttemptFailed(candidate.Model.Key, status, $"{reasonText} (cooldown {cooldownSeconds}s)");
        _log.LogWarning("Upstream {Model} returned {Status}; cooldown {Cooldown}s. {Message}",
            candidate.Model.PublicId, status, cooldownSeconds, message);

        return new AttemptOutcome(false, true, reasonText, status);
    }

    private AttemptOutcome Failed(Candidate candidate, ConnectionConfig conn, RouterConfig config,
        System.Diagnostics.Stopwatch sw, string reason, int? status, bool connectionLevel)
    {
        var seconds = Math.Clamp(config.Routing.ServerErrorCooldownSeconds, 1, config.Routing.MaxCooldownSeconds);
        _runtime.ApplyCooldown(conn.Id, candidate.Model.Key, TimeSpan.FromSeconds(seconds), reason, connectionLevel);
        _runtime.RecordOutcome(conn.Id, candidate.Model.Key, false, sw.Elapsed.TotalMilliseconds, reason);
        _stats.OnAttemptFailed(candidate.Model.Key, status, reason);
        return new AttemptOutcome(false, true, reason, status);
    }

    private static byte[] BuildUpstreamBody(JsonObject original, Candidate candidate, ChatRequirements req,
        bool forceNonStream = false)
    {
        var copy = original.DeepClone().AsObject();
        copy["model"] = candidate.Model.ModelId;
        copy["stream"] = forceNonStream ? false : req.NeedsStreaming;
        if (forceNonStream) copy.Remove("stream_options");

        if (candidate.Model.ContextWindow is not null)
        {
            ClampInt(copy, "max_tokens", candidate.MaxOutputTokens);
            ClampInt(copy, "max_completion_tokens", candidate.MaxOutputTokens);
        }

        return JsonSerializer.SerializeToUtf8Bytes(copy, JsonDefaults.Api);
    }

    private static void ClampInt(JsonObject body, string name, int max)
    {
        if (body[name] is JsonValue v)
        {
            if (v.TryGetValue<int>(out var value) && value > max) body[name] = max;
            else if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p) && p > max) body[name] = max;
        }
    }

    private static async Task<int> ReadWithIdleTimeoutAsync(Stream stream, byte[] buffer, int idleSeconds,
        CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromSeconds(idleSeconds));
        return await stream.ReadAsync(buffer, idle.Token);
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is TimeSpan delta) return delta;
        if (retry?.Date is DateTimeOffset date)
        {
            var diff = date - DateTimeOffset.UtcNow;
            return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
        }
        return null;
    }

    private static (long In, long Out, bool HasUsage) ParseUsage(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                long inTok = 0, outTok = 0;
                bool any = false;
                if (usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt64(out var pi)) { inTok = pi; any = true; }
                if (usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt64(out var ci)) { outTok = ci; any = true; }
                if (any) return (inTok, outTok, true);
            }
        }
        catch { /* usage is optional */ }
        return (0, 0, false);
    }

    internal static bool IsChatCompletion(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("choices", out var choices) &&
                   choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                   choices[0].ValueKind == JsonValueKind.Object &&
                   choices[0].TryGetProperty("message", out var message) &&
                   message.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[16 * 1024];
            using var ms = new MemoryStream();
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0 && ms.Length < 32 * 1024)
                ms.Write(buffer, 0, read);
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            return "";
        }
    }

    private static async Task TryWriteStreamErrorAsync(HttpContext ctx, string message)
    {
        if (ctx.Response.HasStarted is false) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                error = new
                {
                    message = OpenAiErrors.Sanitize(message),
                    type = "server_error",
                    param = (string?)null,
                    code = "stream_interrupted"
                }
            }, JsonDefaults.Api);
            await ctx.Response.WriteAsync($"data: {payload}\n\n");
            await ctx.Response.WriteAsync("data: [DONE]\n\n");
            await ctx.Response.Body.FlushAsync();
        }
        catch { /* client already gone */ }
    }

    private static void AddRouterHeaders(HttpContext ctx, Candidate candidate, int attempts, decimal? cost)
    {
        ctx.Response.Headers["x-lightrouter-model"] = candidate.Model.PublicId;
        ctx.Response.Headers["x-lightrouter-attempts"] = attempts.ToString(CultureInfo.InvariantCulture);
        if (cost is not null)
            ctx.Response.Headers["x-lightrouter-cost-usd"] = cost.Value.ToString("0.########", CultureInfo.InvariantCulture);
        ctx.Response.Headers["x-lightrouter-free"] = candidate.Model.Free == FreeStatus.Free ? "true" : "false";
    }
}
