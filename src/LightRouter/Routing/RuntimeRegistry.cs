using System.Collections.Concurrent;
using LightRouter.Configuration;

namespace LightRouter.Routing;

public sealed class ConnectionRuntime
{
    public required string Id { get; init; }
    public ConnectionConfig Config { get; set; } = new();
    public DateTimeOffset CooldownUntil { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
    /// <summary>Account-wide daily free-model quota exhausted: only free variants cool,
    /// exempt routes (e.g. OpenRouter's `openrouter/free`) stay usable.</summary>
    public DateTimeOffset FreeQuotaCooldownUntil { get; set; }
    public string? FreeQuotaLastError { get; set; }
    public long Requests { get; set; }
    public long Successes { get; set; }
    public long Failures { get; set; }
    public double AvgLatencyMs { get; set; }
    public int ConsecutiveFailures { get; set; }
    public SemaphoreSlim? Concurrency { get; set; }
    public int ConcurrencyLimit { get; set; }

    public long MinuteWindow { get; set; } = -1;
    public int MinuteCount { get; set; }
    public long DayWindow { get; set; } = -1;
    public int DayCount { get; set; }
    public string MonthKey { get; set; } = "";
    public decimal MonthSpend { get; set; }
}

public sealed class ModelRuntime
{
    public required string Key { get; init; }
    public DateTimeOffset CooldownUntil { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
    public long Successes { get; set; }
    public long Failures { get; set; }
    public double AvgLatencyMs { get; set; }
    public DateTimeOffset? LastUsed { get; set; }
    public DateTimeOffset? LastFailure { get; set; }
}

public sealed record ConnectionView(
    string Id, string Name, string Provider, bool Enabled, string Status,
    int? CooldownSeconds, string? LastError, DateTimeOffset? LastErrorAt,
    long Requests, long Successes, long Failures, double AvgLatencyMs,
    int RequestsThisMinute, int RequestsToday, decimal MonthSpend, decimal? MonthlyCostLimit);

/// <summary>
/// In-memory runtime state: cooldowns, local rate counters, reliability/speed metrics and
/// per-connection concurrency slots. Cooldowns survive config hot reload.
/// </summary>
public sealed class RuntimeRegistry
{
    private readonly ConcurrentDictionary<string, ConnectionRuntime> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ModelRuntime> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;
    private readonly object _lock = new();

    public RuntimeRegistry(TimeProvider time) => _time = time;

    public void Sync(RouterConfig config)
    {
        lock (_lock)
        {
            foreach (var c in config.Connections)
            {
                var rt = _connections.GetOrAdd(c.Id, id => new ConnectionRuntime { Id = id });
                rt.Config = c;
                int limit = c.Limits.MaxConcurrentRequests ?? 0;
                if (limit != rt.ConcurrencyLimit)
                {
                    rt.Concurrency?.Dispose();
                    rt.Concurrency = limit > 0 ? new SemaphoreSlim(limit, limit) : null;
                    rt.ConcurrencyLimit = limit;
                }
            }

            foreach (var id in _connections.Keys)
                if (!config.Connections.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
                    _connections.TryRemove(id, out _);
        }
    }

    public ConnectionRuntime? GetConnection(string id) =>
        _connections.TryGetValue(id, out var rt) ? rt : null;

    public ModelRuntime GetModel(string key) => _models.GetOrAdd(key, k => new ModelRuntime { Key = k });

    public bool IsCooling(string connectionId, string modelKey, out TimeSpan remaining, out string? reason)
    {
        var now = _time.GetUtcNow();
        remaining = TimeSpan.Zero;
        reason = null;
        if (_connections.TryGetValue(connectionId, out var conn))
        {
            if (conn.CooldownUntil > now)
            {
                remaining = conn.CooldownUntil - now;
                reason = conn.LastError ?? "connection cooldown";
                return true;
            }
            // The daily free-model cap is account-wide, but only for free variants;
            // exempt endpoints keep working while their account is out of free quota.
            if (conn.FreeQuotaCooldownUntil > now && IsFreeVariant(modelKey))
            {
                remaining = conn.FreeQuotaCooldownUntil - now;
                reason = conn.FreeQuotaLastError ?? "free-model daily quota";
                return true;
            }
        }
        if (_models.TryGetValue(modelKey, out var model) && model.CooldownUntil > now)
        {
            remaining = model.CooldownUntil - now;
            reason = model.LastError ?? "model cooldown";
            return true;
        }
        return false;
    }

    /// <summary>True when a model key ("conn::model") refers to a free variant. Exempt
    /// routes such as OpenRouter's `openrouter/free` are deliberately not matched.</summary>
    public static bool IsFreeVariant(string modelKey)
    {
        var separator = modelKey.IndexOf("::", StringComparison.Ordinal);
        var id = separator >= 0 ? modelKey[(separator + 2)..] : modelKey;
        return id.EndsWith(":free", StringComparison.OrdinalIgnoreCase) ||
               id.EndsWith("-free", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Cools only the free variants of every connection sharing the same upstream
    /// endpoint after a daily free-model quota was exhausted. OpenRouter enforces this cap
    /// globally across accounts/keys, so probing the other keys' free variants is pointless.
    /// Paid/exempt models (e.g. `openrouter/free`) stay usable on those connections.</summary>
    public void ApplyFreeQuotaCooldown(string connectionId, TimeSpan duration, string reason)
    {
        if (duration <= TimeSpan.Zero) return;
        if (!_connections.TryGetValue(connectionId, out var source)) return;
        var now = _time.GetUtcNow();
        var until = now + duration;
        var provider = source.Config.Provider;
        var baseUrl = source.Config.BaseUrl;

        // Free-quota cooldowns are in-memory, so start from the source connection even if
        // Sync has not populated configs for the others yet.
        source.FreeQuotaCooldownUntil = Max(source.FreeQuotaCooldownUntil, until);
        source.FreeQuotaLastError = reason;

        foreach (var conn in _connections.Values)
        {
            if (ReferenceEquals(conn, source)) continue;
            if (!string.Equals(conn.Config.Provider, provider, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(conn.Config.BaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
                continue;
            conn.FreeQuotaCooldownUntil = Max(conn.FreeQuotaCooldownUntil, until);
            conn.FreeQuotaLastError = reason;
        }

        static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    }

    public void ApplyCooldown(string connectionId, string modelKey, TimeSpan duration, string reason, bool connectionLevel)
    {
        if (duration <= TimeSpan.Zero) return;
        var now = _time.GetUtcNow();
        var until = now + duration;
        var model = GetModel(modelKey);
        if (until > model.CooldownUntil) model.CooldownUntil = until;
        model.LastError = reason;
        model.LastErrorAt = now;
        model.LastFailure = now;

        if (connectionLevel && _connections.TryGetValue(connectionId, out var conn))
        {
            if (until > conn.CooldownUntil) conn.CooldownUntil = until;
            conn.LastError = reason;
            conn.LastErrorAt = now;
        }
    }

    public bool HasCapacity(ConnectionRuntime conn, out string? reason)
    {
        reason = null;
        var now = _time.GetUtcNow();
        RefreshWindows(conn, now);

        var limits = conn.Config.Limits;
        if (limits.RequestsPerMinute is int rpm && conn.MinuteCount >= rpm)
        {
            reason = $"local limit: {rpm} requests/minute reached";
            return false;
        }
        if (limits.RequestsPerDay is int rpd && conn.DayCount >= rpd)
        {
            reason = $"local limit: {rpd} requests/day reached";
            return false;
        }
        if (limits.MonthlyCostLimitUsd is decimal cost && conn.MonthSpend >= cost)
        {
            reason = $"local budget reached: {conn.MonthSpend:0.####} / {cost:0.####} USD this month";
            return false;
        }
        return true;
    }

    /// <summary>Checks capacity, counts the attempt and takes a concurrency slot.</summary>
    public bool TryStart(string connectionId, out IDisposable? lease, out string? reason)
    {
        lease = null;
        reason = null;
        if (!_connections.TryGetValue(connectionId, out var conn))
        {
            reason = "connection is not configured";
            return false;
        }
        if (!HasCapacity(conn, out reason)) return false;

        if (conn.Concurrency is { } sem)
        {
            if (!sem.Wait(0))
            {
                reason = "connection concurrency limit reached";
                return false;
            }
            lease = new SlotLease(sem);
        }

        var now = _time.GetUtcNow();
        RefreshWindows(conn, now);
        conn.MinuteCount++;
        conn.DayCount++;
        conn.Requests++;
        return true;
    }

    public void RecordOutcome(string connectionId, string modelKey, bool success, double latencyMs, string? error)
    {
        var now = _time.GetUtcNow();
        var model = GetModel(modelKey);
        model.LastUsed = now;
        if (success)
        {
            model.Successes++;
            model.AvgLatencyMs = Ewma(model.AvgLatencyMs, latencyMs);
        }
        else
        {
            model.Failures++;
            model.LastFailure = now;
            if (error is not null) model.LastError = error;
        }

        if (_connections.TryGetValue(connectionId, out var conn))
        {
            if (success)
            {
                conn.Successes++;
                conn.ConsecutiveFailures = 0;
                conn.AvgLatencyMs = Ewma(conn.AvgLatencyMs, latencyMs);
                conn.CooldownUntil = DateTimeOffset.MinValue;
                conn.LastError = null;
            }
            else
            {
                conn.Failures++;
                conn.ConsecutiveFailures++;
                conn.LastError = error;
                conn.LastErrorAt = now;
            }
        }
    }

    private static double Ewma(double current, double sample) =>
        current <= 0 ? sample : current * 0.7 + sample * 0.3;

    public double Reliability(string modelKey)
    {
        var m = GetModel(modelKey);
        return (m.Successes + 1.0) / (m.Successes + m.Failures + 2.0);
    }

    public double SpeedScore(string modelKey)
    {
        var m = GetModel(modelKey);
        if (m.AvgLatencyMs <= 0) return 0.5;
        return Math.Clamp(1.0 - m.AvgLatencyMs / 20_000.0, 0.05, 1.0);
    }

    public double QuotaScore(string connectionId)
    {
        if (!_connections.TryGetValue(connectionId, out var conn)) return 0.5;
        var limits = conn.Config.Limits;
        var now = _time.GetUtcNow();
        RefreshWindows(conn, now);

        var ratios = new List<double>(3);
        if (limits.RequestsPerMinute is int rpm && rpm > 0)
            ratios.Add(Math.Clamp(1.0 - (double)conn.MinuteCount / rpm, 0, 1));
        if (limits.RequestsPerDay is int rpd && rpd > 0)
            ratios.Add(Math.Clamp(1.0 - (double)conn.DayCount / rpd, 0, 1));
        if (limits.MonthlyCostLimitUsd is decimal cost && cost > 0)
            ratios.Add(Math.Clamp(1.0 - (double)(conn.MonthSpend / cost), 0, 1));

        return ratios.Count == 0 ? 0.5 : ratios.Average();
    }

    public void AddSpend(string connectionId, decimal amount)
    {
        if (amount <= 0) return;
        if (!_connections.TryGetValue(connectionId, out var conn)) return;
        var now = _time.GetUtcNow();
        RefreshWindows(conn, now);
        conn.MonthSpend += amount;
    }

    public decimal MonthSpend(string connectionId) =>
        _connections.TryGetValue(connectionId, out var conn) ? conn.MonthSpend : 0m;

    private void RefreshWindows(ConnectionRuntime conn, DateTimeOffset now)
    {
        long minute = now.ToUnixTimeSeconds() / 60;
        if (conn.MinuteWindow != minute)
        {
            conn.MinuteWindow = minute;
            conn.MinuteCount = 0;
        }
        long day = DateOnly.FromDateTime(now.UtcDateTime).DayNumber;
        if (conn.DayWindow != day)
        {
            conn.DayWindow = day;
            conn.DayCount = 0;
        }
        var month = now.UtcDateTime.ToString("yyyy-MM");
        if (conn.MonthKey != month)
        {
            conn.MonthKey = month;
            conn.MonthSpend = 0m;
        }
    }

    public IReadOnlyList<ConnectionView> Snapshot()
    {
        var now = _time.GetUtcNow();
        var list = new List<ConnectionView>();
        foreach (var conn in _connections.Values.OrderBy(c => c.Config.Priority).ThenBy(c => c.Id))
        {
            RefreshWindows(conn, now);
            var cooling = conn.CooldownUntil > now;
            var freeQuotaCooling = conn.FreeQuotaCooldownUntil > now;
            var coolingUntil = cooling && conn.CooldownUntil > conn.FreeQuotaCooldownUntil
                ? conn.CooldownUntil
                : freeQuotaCooling ? conn.FreeQuotaCooldownUntil : DateTimeOffset.MinValue;
            var capacity = HasCapacity(conn, out var capacityReason);
            var status = !conn.Config.Enabled ? "disabled"
                : cooling || freeQuotaCooling ? "cooldown"
                : !capacity ? "exhausted"
                : "ready";
            var statusError = cooling ? conn.LastError : freeQuotaCooling ? conn.FreeQuotaLastError : null;
            list.Add(new ConnectionView(
                conn.Id, conn.Config.Name, conn.Config.Provider, conn.Config.Enabled, status,
                cooling || freeQuotaCooling ? (int)Math.Ceiling((coolingUntil - now).TotalSeconds) : null,
                statusError ?? conn.LastError ?? (capacity ? null : capacityReason), conn.LastErrorAt,
                conn.Requests, conn.Successes, conn.Failures, Math.Round(conn.AvgLatencyMs),
                conn.MinuteCount, conn.DayCount, conn.MonthSpend, conn.Config.Limits.MonthlyCostLimitUsd));
        }
        return list;
    }

    public void ResetCooldowns()
    {
        var now = _time.GetUtcNow();
        foreach (var m in _models.Values) m.CooldownUntil = DateTimeOffset.MinValue;
        foreach (var c in _connections.Values)
        {
            c.CooldownUntil = DateTimeOffset.MinValue;
            c.FreeQuotaCooldownUntil = DateTimeOffset.MinValue;
            c.FreeQuotaLastError = null;
        }
    }

    private sealed class SlotLease : IDisposable
    {
        private SemaphoreSlim? _sem;
        public SlotLease(SemaphoreSlim sem) => _sem = sem;
        public void Dispose() => Interlocked.Exchange(ref _sem, null)?.Release();
    }
}
