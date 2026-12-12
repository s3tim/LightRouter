using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using LightRouter.Configuration;
using LightRouter.Providers;
using Microsoft.Extensions.Logging;

namespace LightRouter.Models;

public sealed record ModelResolution(ModelDescriptor? Model, bool IsAuto, string? Error);

/// <summary>
/// Builds the model registry from config-declared models plus provider catalogs.
/// Only provider-published or user-declared metadata is used; nothing is invented.
/// </summary>
public sealed class ModelRegistry
{
    private readonly ConfigStore _store;
    private readonly IUpstreamTransport _transport;
    private readonly AppPaths _paths;
    private readonly ILogger<ModelRegistry> _log;

    private readonly ConcurrentDictionary<string, CatalogState> _catalogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _rebuildLock = new();
    private readonly object _cacheLock = new();
    private volatile ModelDescriptor[] _models = Array.Empty<ModelDescriptor>();

    public ModelRegistry(ConfigStore store, IUpstreamTransport transport, AppPaths paths, ILogger<ModelRegistry> log)
    {
        _store = store;
        _transport = transport;
        _paths = paths;
        _log = log;
    }

    public event Action? Updated;

    public IReadOnlyList<ModelDescriptor> All => _models;

    public void Initialize()
    {
        LoadCache();
        Rebuild();
        _store.Changed += _ => Rebuild();
    }

    public void Rebuild()
    {
        lock (_rebuildLock)
        {
            var config = _store.Current;
            var result = new List<ModelDescriptor>();

            foreach (var conn in config.Connections)
            {
                var catalog = TryGetCatalog(conn.Id);
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in conn.AllowedModels)
                    if (m != "*") ids.Add(m);
                if (conn.AllowDiscoveredModels)
                    foreach (var m in catalog?.Models ?? new List<DiscoveredModel>())
                        ids.Add(m.Id);

                foreach (var id in ids)
                {
                    var discovered = catalog?.Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                    var ov = FindOverride(config, conn.Id, id);

                    var free = ResolveFree(id, discovered, ov);
                    var tags = (ov?.Tags ?? discovered?.Tags ?? new List<string>())
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .Select(t => t.Trim().ToLowerInvariant())
                        .Distinct()
                        .ToArray();

                    result.Add(new ModelDescriptor
                    {
                        ConnectionId = conn.Id,
                        Provider = conn.Provider,
                        ModelId = id,
                        DisplayName = discovered?.Id ?? id,
                        CostInputPerMillion = ov?.CostInputPerMillion ?? discovered?.CostInputPerMillion,
                        CostOutputPerMillion = ov?.CostOutputPerMillion ?? discovered?.CostOutputPerMillion,
                        Free = free,
                        ContextWindow = ov?.ContextWindow ?? discovered?.ContextWindow,
                        SupportsVision = ov?.Vision ?? discovered?.Vision,
                        SupportsTools = ov?.Tools ?? discovered?.Tools,
                        SupportsStreaming = ov?.Streaming,
                        SupportsJsonMode = ov?.JsonMode ?? discovered?.JsonMode,
                        Priority = ov?.Priority ?? conn.Priority,
                        Enabled = ov?.Enabled ?? true,
                        Tags = tags,
                        Source = ov is not null ? "override" : discovered is not null ? "discovered" : "config"
                    });
                }
            }

            _models = result
                .OrderByDescending(m => m.Priority)
                .ThenBy(m => m.ConnectionId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.ModelId, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            Updated?.Invoke();
        }
    }

    private static FreeStatus ResolveFree(string modelId, DiscoveredModel? discovered, ModelOverride? ov)
    {
        if (ov?.Free is bool f) return f ? FreeStatus.Free : FreeStatus.Paid;
        // OpenRouter publishes ":free" variants; OpenCode Console uses the "-free" suffix.
        if (modelId.EndsWith(":free", StringComparison.OrdinalIgnoreCase) ||
            modelId.EndsWith("-free", StringComparison.OrdinalIgnoreCase)) return FreeStatus.Free;
        if (discovered?.CostInputPerMillion is decimal ci && discovered.CostOutputPerMillion is decimal co)
            return ci == 0m && co == 0m ? FreeStatus.Free : FreeStatus.Paid;
        return FreeStatus.Unknown;
    }

    private static ModelOverride? FindOverride(RouterConfig config, string connection, string model)
    {
        return config.ModelOverrides.FirstOrDefault(o =>
                   string.Equals(o.Connection, connection, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(o.Model, model, StringComparison.OrdinalIgnoreCase))
               ?? config.ModelOverrides.FirstOrDefault(o =>
                   string.Equals(o.Connection, connection, StringComparison.OrdinalIgnoreCase) && o.Model == "*");
    }

    public ModelResolution Resolve(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return new ModelResolution(null, true, null);

        var s = requested.Trim();
        // Some clients prefix every model with the provider id (e.g. OpenCode: "lightrouter/...").
        if (s.StartsWith("lightrouter/", StringComparison.OrdinalIgnoreCase))
            s = s.Substring("lightrouter/".Length);
        var lastSegment = s.Split('/').Last();
        if (s.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("router", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("default", StringComparison.OrdinalIgnoreCase) ||
            lastSegment.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return new ModelResolution(null, true, null);

        var models = _models;
        var byPublic = models.FirstOrDefault(m => m.PublicId.Equals(s, StringComparison.OrdinalIgnoreCase));
        if (byPublic is not null) return new ModelResolution(byPublic, false, null);

        var byKey = models.FirstOrDefault(m => m.Key.Equals(s, StringComparison.OrdinalIgnoreCase));
        if (byKey is not null) return new ModelResolution(byKey, false, null);

        var bare = models.Where(m => m.ModelId.Equals(s, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (bare.Length == 1) return new ModelResolution(bare[0], false, null);
        if (bare.Length > 1)
            return new ModelResolution(null, false,
                $"Model id '{s}' exists on several connections; use the full id (connection/model).");
        return new ModelResolution(null, false, $"Unknown model '{s}'.");
    }

    public CatalogState? TryGetCatalog(string connectionId) =>
        _catalogs.TryGetValue(connectionId, out var c) ? c : null;

    public IReadOnlyDictionary<string, CatalogState> Catalogs => _catalogs;

    public async Task<IReadOnlyList<RefreshResult>> RefreshAsync(IReadOnlyCollection<string>? connectionIds, CancellationToken ct)
    {
        var config = _store.Current;
        var targets = config.Connections
            .Where(c => connectionIds is null || connectionIds.Count == 0 ||
                        connectionIds.Contains(c.Id, StringComparer.OrdinalIgnoreCase))
            .ToList();

        var results = await Task.WhenAll(targets.Select(c => RefreshOneAsync(c, ct)));
        if (results.Any(r => r.Ok)) SaveCache();
        Rebuild();
        return results;
    }

    private async Task<RefreshResult> RefreshOneAsync(ConnectionConfig conn, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var url = ProviderUrls.ModelsUrl(conn);
            using var response = await _transport.SendAsync(conn, HttpMethod.Get, url, null, timeout.Token);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var error = $"catalog endpoint returned HTTP {(int)response.StatusCode}";
                SetCatalog(conn.Id, new CatalogState
                {
                    Models = TryGetCatalog(conn.Id)?.Models ?? new List<DiscoveredModel>(),
                    LastRefresh = DateTimeOffset.Now,
                    LastError = error,
                    Supported = response.StatusCode != System.Net.HttpStatusCode.NotFound
                });
                _log.LogInformation("Model catalog for {Connection} unavailable: {Error}", conn.Id, error);
                return new RefreshResult(conn.Id, false, 0, error);
            }

            var parsed = ParseCatalog(body);
            if (parsed.Error is not null)
            {
                SetCatalog(conn.Id, new CatalogState
                {
                    Models = TryGetCatalog(conn.Id)?.Models ?? new List<DiscoveredModel>(),
                    LastRefresh = DateTimeOffset.Now,
                    LastError = parsed.Error
                });
                return new RefreshResult(conn.Id, false, 0, parsed.Error);
            }

            SetCatalog(conn.Id, new CatalogState
            {
                Models = parsed.Models,
                LastRefresh = DateTimeOffset.Now,
                LastError = null,
                Supported = true
            });
            _log.LogInformation("Model catalog for {Connection}: {Count} models.", conn.Id, parsed.Models.Count);
            return new RefreshResult(conn.Id, true, parsed.Models.Count, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new RefreshResult(conn.Id, false, 0, "catalog refresh timed out");
        }
        catch (Exception ex)
        {
            _log.LogWarning("Model catalog refresh for {Connection} failed: {Message}", conn.Id, ex.Message);
            return new RefreshResult(conn.Id, false, 0, ex.Message);
        }
    }

    private void SetCatalog(string connectionId, CatalogState state)
    {
        _catalogs[connectionId] = state;
    }

    public sealed record ParsedCatalog(List<DiscoveredModel> Models, string? Error);

    public static ParsedCatalog ParseCatalog(ReadOnlySpan<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body.ToArray());
            var root = doc.RootElement;
            JsonElement items;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                items = data;
            else if (root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                items = models;
            else
                return new ParsedCatalog(new List<DiscoveredModel>(), "unrecognized catalog format");

            var list = new List<DiscoveredModel>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = GetString(item, "id") ?? GetString(item, "name");
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (id.StartsWith("models/", StringComparison.Ordinal)) id = id.Substring("models/".Length);

                decimal? costIn = null, costOut = null;
                if (item.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object)
                {
                    var pIn = GetDecimal(pricing, "prompt");
                    var pOut = GetDecimal(pricing, "completion");
                    // Provider prices are USD per token; the registry stores USD per million tokens.
                    if (pIn is not null) costIn = decimal.Round(pIn.Value * 1_000_000m, 6);
                    if (pOut is not null) costOut = decimal.Round(pOut.Value * 1_000_000m, 6);
                }

                int? ctx = GetInt(item, "context_length") ?? GetInt(item, "inputTokenLimit") ??
                           GetInt(item, "context_window");
                bool? vision = null, tools = null, json = null;

                if (item.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object)
                {
                    if (arch.TryGetProperty("input_modalities", out var mods) && mods.ValueKind == JsonValueKind.Array)
                        vision = mods.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String &&
                            x.GetString()!.Contains("image", StringComparison.OrdinalIgnoreCase));
                    var modality = GetString(arch, "modality");
                    if (modality is not null && modality.Contains("image", StringComparison.OrdinalIgnoreCase)) vision = true;
                }

                if (item.TryGetProperty("supported_parameters", out var pars) && pars.ValueKind == JsonValueKind.Array)
                {
                    var names = pars.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? "").ToArray();
                    if (names.Length > 0)
                    {
                        tools = names.Contains("tools", StringComparer.OrdinalIgnoreCase);
                        json = names.Contains("response_format", StringComparer.OrdinalIgnoreCase) ||
                               names.Contains("structured_outputs", StringComparer.OrdinalIgnoreCase);
                    }
                }

                // Google's native catalog exposes generation methods; generateContent implies
                // a usable chat endpoint but says nothing about tool/vision support.

                list.Add(new DiscoveredModel
                {
                    Id = id,
                    CostInputPerMillion = costIn,
                    CostOutputPerMillion = costOut,
                    ContextWindow = ctx,
                    Vision = vision,
                    Tools = tools,
                    JsonMode = json
                });
            }

            return new ParsedCatalog(list, null);
        }
        catch (Exception ex)
        {
            return new ParsedCatalog(new List<DiscoveredModel>(), "catalog parse failed: " + ex.Message);
        }
    }

    private static string? GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static decimal? GetDecimal(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetDecimal(out var d)) return d;
        if (p.ValueKind == JsonValueKind.String &&
            decimal.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    private static int? GetInt(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var i)) return i;
        if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out var s)) return s;
        return null;
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_paths.CatalogCachePath)) return;
            var cached = JsonSerializer.Deserialize<Dictionary<string, CatalogState>>(
                File.ReadAllBytes(_paths.CatalogCachePath), JsonDefaults.Options);
            if (cached is null) return;
            foreach (var (id, state) in cached)
                _catalogs[id] = state;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Model catalog cache could not be loaded: {Message}", ex.Message);
        }
    }

    private void SaveCache()
    {
        lock (_cacheLock)
        {
            try
            {
                var copy = _catalogs.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(copy, JsonDefaults.Options);
                var tmp = _paths.CatalogCachePath + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, _paths.CatalogCachePath, true);
            }
            catch (Exception ex)
            {
                _log.LogWarning("Model catalog cache save failed: {Message}", ex.Message);
            }
        }
    }
}
