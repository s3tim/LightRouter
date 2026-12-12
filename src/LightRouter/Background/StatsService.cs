using System.Text.Json;
using LightRouter.Configuration;
using LightRouter.Models;

namespace LightRouter.Background;

public sealed class ModelStat
{
    public long Requests { get; set; }
    public long Successes { get; set; }
    public long Failures { get; set; }
    public long FreeRequests { get; set; }
    public long TokensIn { get; set; }
    public long TokensOut { get; set; }
    public decimal EstimatedCost { get; set; }
    public DateTimeOffset? LastUsed { get; set; }
}

public sealed class EventEntry
{
    public DateTimeOffset Ts { get; set; }
    public string Level { get; set; } = "info";
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class SavedStats
{
    public long TotalRequests { get; set; }
    public long SuccessRequests { get; set; }
    public long FailedRequests { get; set; }
    public long BlockedRequests { get; set; }
    public long CanceledRequests { get; set; }
    public long Fallbacks { get; set; }
    public long FreeRequests { get; set; }
    public long PaidRequests { get; set; }
    public decimal EstimatedSpend { get; set; }
    public string MonthKey { get; set; } = "";
    public decimal MonthSpend { get; set; }
    public Dictionary<string, decimal> ProfileMonthSpend { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ModelStat> ByModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<EventEntry> Events { get; set; } = new();
    public string? LastModel { get; set; }
    public string? LastCategory { get; set; }
    public string? LastMode { get; set; }
    public string? LastProfile { get; set; }
}

public sealed record ModelStatView(
    string Key, string Connection, string Model, long Requests, long Successes, long Failures,
    long FreeRequests, long TokensIn, long TokensOut, decimal EstimatedCost, DateTimeOffset? LastUsed);

public sealed record StatsView(
    long TotalRequests, long SuccessRequests, long FailedRequests, long BlockedRequests, long CanceledRequests,
    long Fallbacks, long FreeRequests, long PaidRequests,
    decimal EstimatedSpend, decimal MonthSpend, string MonthKey,
    string? LastModel, string? LastCategory, string? LastMode, string? LastProfile,
    DateTimeOffset StartedAt, long UptimeSeconds, long EventsDropped,
    IReadOnlyList<ModelStatView> Models, IReadOnlyList<EventEntry> Events);

/// <summary>Thread-safe in-process statistics. Persisted atomically every 30 seconds.</summary>
public sealed class StatsService
{
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<StatsService> _log;
    private readonly object _lock = new();
    private readonly DateTimeOffset _startedAt;
    private SavedStats _data = new();
    private bool _dirty;
    private long _eventsDropped;

    public StatsService(AppPaths paths, TimeProvider time, ILogger<StatsService> log)
    {
        _paths = paths;
        _time = time;
        _log = log;
        _startedAt = time.GetUtcNow();
        Load();
    }

    public decimal MonthSpend
    {
        get { lock (_lock) { RollMonth(); return _data.MonthSpend; } }
    }

    public decimal ProfileMonthSpend(string profileId)
    {
        lock (_lock)
        {
            RollMonth();
            return _data.ProfileMonthSpend.TryGetValue(profileId, out var v) ? v : 0m;
        }
    }

    public void OnRequestReceived()
    {
        lock (_lock)
        {
            RollMonth();
            _data.TotalRequests++;
            _dirty = true;
        }
    }

    public void OnRequestBlocked(string reason)
    {
        lock (_lock)
        {
            _data.BlockedRequests++;
            _dirty = true;
            AddEventLocked("warn", "blocked", reason);
        }
    }

    public void OnRequestCanceled()
    {
        lock (_lock)
        {
            _data.CanceledRequests++;
            _dirty = true;
        }
    }

    public void OnAttemptFailed(string modelKey, int? status, string reason)
    {
        lock (_lock)
        {
            var stat = GetModelLocked(modelKey);
            stat.Failures++;
            _dirty = true;
            var code = status is null ? "" : $"HTTP {status}: ";
            AddEventLocked("warn", "attempt_failed", $"{Display(modelKey)} -> {code}{reason}");
        }
    }

    public void OnFallback(string fromKey, string toKey, string reason)
    {
        lock (_lock)
        {
            _data.Fallbacks++;
            _dirty = true;
            AddEventLocked("info", "fallback", $"{Display(fromKey)} failed ({reason}) -> trying {Display(toKey)}");
        }
    }

    public void OnRequestSucceeded(ModelDescriptor model, decimal? cost, long tokensIn, long tokensOut,
        double latencyMs, bool stream, string profileId)
    {
        lock (_lock)
        {
            RollMonth();
            _data.SuccessRequests++;
            if (model.Free == FreeStatus.Free) _data.FreeRequests++;
            else _data.PaidRequests++;
            if (cost is > 0m)
            {
                _data.EstimatedSpend += cost.Value;
                _data.MonthSpend += cost.Value;
                _data.ProfileMonthSpend.TryGetValue(profileId, out var p);
                _data.ProfileMonthSpend[profileId] = p + cost.Value;
            }

            var stat = GetModelLocked(model.Key);
            stat.Requests++;
            stat.Successes++;
            if (model.Free == FreeStatus.Free) stat.FreeRequests++;
            stat.TokensIn += Math.Max(0, tokensIn);
            stat.TokensOut += Math.Max(0, tokensOut);
            if (cost is > 0m) stat.EstimatedCost += cost.Value;
            stat.LastUsed = _time.GetUtcNow();

            _data.LastModel = model.PublicId;
            _data.LastProfile = profileId;
            _dirty = true;
            AddEventLocked("info", "success",
                $"{model.PublicId} ok in {latencyMs:0} ms{(stream ? " (stream)" : "")}" +
                (cost is > 0m ? $", est. ${cost:0.######}" : ""));
        }
    }

    public void OnRequestFailed(string reason)
    {
        lock (_lock)
        {
            _data.FailedRequests++;
            _dirty = true;
            AddEventLocked("error", "request_failed", reason);
        }
    }

    public void SetLast(string modelPublicId, string category, string mode, string profileId)
    {
        lock (_lock)
        {
            _data.LastModel = modelPublicId;
            _data.LastCategory = category;
            _data.LastMode = mode;
            _data.LastProfile = profileId;
            _dirty = true;
        }
    }

    public void AddEvent(string level, string kind, string message)
    {
        lock (_lock) AddEventLocked(level, kind, message);
    }

    private void AddEventLocked(string level, string kind, string message)
    {
        _data.Events.Add(new EventEntry { Ts = _time.GetUtcNow(), Level = level, Kind = kind, Message = message });
        if (_data.Events.Count > 200)
        {
            _data.Events.RemoveRange(0, _data.Events.Count - 200);
            _eventsDropped++;
        }
        _dirty = true;
    }

    private ModelStat GetModelLocked(string key)
    {
        if (!_data.ByModel.TryGetValue(key, out var stat))
        {
            stat = new ModelStat();
            _data.ByModel[key] = stat;
        }
        return stat;
    }

    private void RollMonth()
    {
        var month = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM");
        if (_data.MonthKey == month) return;
        if (!string.IsNullOrEmpty(_data.MonthKey))
        {
            _data.MonthSpend = 0m;
            _data.ProfileMonthSpend.Clear();
        }
        _data.MonthKey = month;
        _dirty = true;
    }

    public StatsView Snapshot()
    {
        lock (_lock)
        {
            RollMonth();
            var models = _data.ByModel
                .OrderByDescending(kv => kv.Value.Requests)
                .Select(kv =>
                {
                    var parts = kv.Key.Split("::", 2);
                    return new ModelStatView(kv.Key, parts[0], parts.Length > 1 ? parts[1] : kv.Key,
                        kv.Value.Requests, kv.Value.Successes, kv.Value.Failures, kv.Value.FreeRequests,
                        kv.Value.TokensIn, kv.Value.TokensOut, kv.Value.EstimatedCost, kv.Value.LastUsed);
                })
                .ToArray();

            return new StatsView(
                _data.TotalRequests, _data.SuccessRequests, _data.FailedRequests, _data.BlockedRequests,
                _data.CanceledRequests, _data.Fallbacks, _data.FreeRequests, _data.PaidRequests,
                _data.EstimatedSpend, _data.MonthSpend, _data.MonthKey,
                _data.LastModel, _data.LastCategory, _data.LastMode, _data.LastProfile,
                _startedAt, (long)(_time.GetUtcNow() - _startedAt).TotalSeconds, _eventsDropped,
                models, _data.Events.ToArray());
        }
    }

    private static string Display(string key)
    {
        var parts = key.Split("::", 2);
        return parts.Length > 1 ? parts[0] + "/" + parts[1] : key;
    }

    public void SaveIfDirty()
    {
        SavedStats copy;
        lock (_lock)
        {
            if (!_dirty) return;
            _dirty = false;
            copy = _data;
        }
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(copy, JsonDefaults.Options);
            var tmp = _paths.StatsPath + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, _paths.StatsPath, true);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Stats save failed: {Message}", ex.Message);
            lock (_lock) _dirty = true;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_paths.StatsPath)) return;
            var loaded = JsonSerializer.Deserialize<SavedStats>(File.ReadAllBytes(_paths.StatsPath), JsonDefaults.Options);
            if (loaded is null) return;
            loaded.ProfileMonthSpend ??= new(StringComparer.OrdinalIgnoreCase);
            loaded.ByModel ??= new(StringComparer.OrdinalIgnoreCase);
            loaded.Events ??= new();
            if (!string.Equals(loaded.MonthKey, _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM")))
            {
                loaded.MonthKey = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM");
                loaded.MonthSpend = 0m;
                loaded.ProfileMonthSpend.Clear();
            }
            _data = loaded;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Stats file could not be loaded: {Message}", ex.Message);
        }
    }
}
