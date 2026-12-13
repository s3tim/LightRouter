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
        var payload = BuildUpstreamBody(originalBody, candidate, req);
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
                $"timeout after {config.Routing.RequestTimeoutSeconds}s", null, connectionLevel: true);
        }
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "network error: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: true);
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

            if (req.NeedsStreaming)
                return await StreamAsync(ctx, response, candidate, conn, config, profile, req, attemptNumber, sw, cts, ct);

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
        catch (Exception ex)
        {
            return Failed(candidate, conn, config, sw,
                "response read failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: true);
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
                "stream open failed: " + OpenAiErrors.Sanitize(ex.Message), null, connectionLevel: true);
        }

        var buffer = new byte[16 * 1024];
        int first;
        try
        {
            first = await ReadWithIdleTimeoutAsync(stream, buffer, config.Routing.StreamIdleTimeoutSeconds, ct);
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

        if (first <= 0)
        {
            return Failed(candidate, conn, config, sw,
                "upstream returned an empty stream", null, connectionLevel: false);
        }

        // First bytes are about to reach the client: from this point fallback is forbidden.
        cts.CancelAfter(Timeout.InfiniteTimeSpan);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-cache, no-transform";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        AddRouterHeaders(ctx, candidate, attemptNumber, candidate.EstimatedCost);

        long totalBytes = first;
        try
        {
            await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, first), ct);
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

    private async Task<AttemptOutcome> ClassifyHttpFailureAsync(HttpContext ctx, Candidate candidate,
        ConnectionConfig conn, RouterConfig config, System.Diagnostics.Stopwatch sw,
        HttpResponseMessage response, int status, string message, CancellationToken ct)
    {
        bool isPayment = status == 402;
        bool isAuth = status is 401 or 403;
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
        bool connectionLevel = isAuth || isPayment;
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

    private static byte[] BuildUpstreamBody(JsonObject original, Candidate candidate, ChatRequirements req)
    {
        var copy = original.DeepClone().AsObject();
        copy["model"] = candidate.Model.ModelId;
        copy["stream"] = req.NeedsStreaming;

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
