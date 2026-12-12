using LightRouter.Configuration;
using LightRouter.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightRouter.Background;

/// <summary>Watches config.json for external edits and hot-reloads them (3s low-frequency check).</summary>
public sealed class ConfigWatcher : BackgroundService
{
    private readonly ConfigStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<ConfigWatcher> _log;

    public ConfigWatcher(ConfigStore store, TimeProvider time, ILogger<ConfigWatcher> log)
    {
        _store = store;
        _time = time;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3), _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                _store.ReloadFromDiskIfChanged();
            }
            catch (Exception ex)
            {
                _log.LogWarning("Config hot-reload check failed: {Message}", ex.Message);
            }
        }
    }
}

public sealed class StatsPersistenceService : BackgroundService
{
    private readonly StatsService _stats;
    private readonly TimeProvider _time;

    public StatsPersistenceService(StatsService stats, TimeProvider time)
    {
        _stats = stats;
        _time = time;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                _stats.SaveIfDirty();
        }
        finally
        {
            _stats.SaveIfDirty();
        }
    }
}

/// <summary>Refreshes provider catalogs once after startup and then rarely (default: 6 hours).</summary>
public sealed class CatalogRefreshService : BackgroundService
{
    private readonly ConfigStore _store;
    private readonly ModelRegistry _registry;
    private readonly TimeProvider _time;
    private readonly ILogger<CatalogRefreshService> _log;
    private readonly bool _enabled;

    public CatalogRefreshService(ConfigStore store, ModelRegistry registry, TimeProvider time,
        ILogger<CatalogRefreshService> log, bool enabled = true)
    {
        _store = store;
        _registry = registry;
        _time = time;
        _log = log;
        _enabled = enabled;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), _time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (_store.Current.Connections.Count > 0)
                {
                    try
                    {
                        await _registry.RefreshAsync(null, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning("Catalog refresh cycle failed: {Message}", ex.Message);
                    }
                }

                var hours = _store.Current.Routing.CatalogRefreshHours;
                if (hours <= 0) return;
                await Task.Delay(TimeSpan.FromHours(hours), _time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
