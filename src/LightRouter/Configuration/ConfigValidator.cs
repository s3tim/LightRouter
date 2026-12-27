using System.Text.RegularExpressions;

namespace LightRouter.Configuration;

public static class ConfigValidator
{
    private static readonly Regex IdPattern = new("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    public sealed record Result(List<string> Errors, List<string> Warnings)
    {
        public bool Ok => Errors.Count == 0;
    }

    /// <summary>Normalizes names/ids in place. Never invents permissive values.</summary>
    public static void Normalize(RouterConfig config)
    {
        config.Mode = (config.Mode ?? Modes.ZeroCost).Trim().ToLowerInvariant();
        config.ActiveProfile = (config.ActiveProfile ?? "").Trim();
        config.Profiles ??= new();
        config.Connections ??= new();
        config.ModelOverrides ??= new();
        config.EnabledModels = (config.EnabledModels ?? new()).Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        config.FallbackChain = (config.FallbackChain ?? new()).Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
        config.Weights ??= new();
        config.Routing ??= new();
        config.Budget ??= new();
        config.Server ??= new();

        foreach (var c in config.Connections)
        {
            c.Id = (c.Id ?? "").Trim();
            c.Name = (c.Name ?? "").Trim();
            c.Provider = (c.Provider ?? "").Trim();
            c.BaseUrl = (c.BaseUrl ?? "").Trim().TrimEnd('/');
            c.ChatPath = string.IsNullOrWhiteSpace(c.ChatPath) ? "/chat/completions" : c.ChatPath.Trim();
            c.ModelsPath = string.IsNullOrWhiteSpace(c.ModelsPath) ? "/models" : c.ModelsPath.Trim();
            c.WireApi = string.IsNullOrWhiteSpace(c.WireApi)
                ? "chat"
                : c.WireApi.Trim().ToLowerInvariant();
            c.SystemPromptPrefix = string.IsNullOrWhiteSpace(c.SystemPromptPrefix) ? null : c.SystemPromptPrefix.Trim();
            c.AuthType = string.IsNullOrWhiteSpace(c.AuthType) ? "bearer" : c.AuthType.Trim().ToLowerInvariant();
            c.AllowedModels = (c.AllowedModels ?? new()).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            c.Priority = Math.Clamp(c.Priority, 0, 1000);
            c.Limits ??= new();
        }

        foreach (var p in config.Profiles)
        {
            p.Id = (p.Id ?? "").Trim();
            p.Name = string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name.Trim();
            p.Mode = string.IsNullOrWhiteSpace(p.Mode) ? null : p.Mode.Trim().ToLowerInvariant();
            p.Allowed = (p.Allowed ?? new())
                .Where(g => !string.IsNullOrWhiteSpace(g.Connection) && !string.IsNullOrWhiteSpace(g.Model))
                .Select(g => new ModelGrant { Connection = g.Connection.Trim(), Model = g.Model.Trim() })
                .GroupBy(g => (g.Connection.ToLowerInvariant(), g.Model.ToLowerInvariant()))
                .Select(g => g.First())
                .ToList();
            p.DeniedConnections = (p.DeniedConnections ?? new()).Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            p.ManualModels = (p.ManualModels ?? new()).Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(NormalizeModelRef).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        foreach (var o in config.ModelOverrides)
        {
            o.Connection = (o.Connection ?? "").Trim();
            o.Model = string.IsNullOrWhiteSpace(o.Model) ? "*" : o.Model.Trim();
        }

        config.Server.Host = string.IsNullOrWhiteSpace(config.Server.Host) ? "127.0.0.1" : config.Server.Host.Trim();
        config.Server.Port = config.Server.Port == 0 ? 18787 : config.Server.Port;
        config.Server.MaxRequestBytes = Math.Clamp(config.Server.MaxRequestBytes, 64 * 1024, 64L * 1024 * 1024);
        config.Server.MaxConcurrentRequests = Math.Clamp(config.Server.MaxConcurrentRequests, 1, 256);
        config.Server.ShutdownTimeoutSeconds = Math.Clamp(config.Server.ShutdownTimeoutSeconds, 1, 60);

        // Client API keys: keep hashes only, and keep the primary hash
        // (ClientKeySha256) in sync with the list in both directions.
        var server = config.Server;
        server.ClientKeySha256 = (server.ClientKeySha256 ?? "").Trim().ToLowerInvariant();
        server.ClientKeys = (server.ClientKeys ?? new())
            .Where(k => k is not null && !string.IsNullOrWhiteSpace(k.Hash))
            .Select(k => new ClientKeyRecord
            {
                Hash = k.Hash.Trim().ToLowerInvariant(),
                Label = string.IsNullOrWhiteSpace(k.Label) ? null : k.Label.Trim(),
                CreatedAt = k.CreatedAt
            })
            .Where(k => Sha256Pattern.IsMatch(k.Hash))
            .GroupBy(k => k.Hash, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (Sha256Pattern.IsMatch(server.ClientKeySha256) &&
            server.ClientKeys.All(k => !string.Equals(k.Hash, server.ClientKeySha256, StringComparison.OrdinalIgnoreCase)))
        {
            server.ClientKeys.Insert(0, new ClientKeyRecord { Hash = server.ClientKeySha256, Label = "основной" });
        }
        if (string.IsNullOrEmpty(server.ClientKeySha256) && server.ClientKeys.Count > 0)
            server.ClientKeySha256 = server.ClientKeys[0].Hash;

        config.Routing.MaxAttempts = Math.Clamp(config.Routing.MaxAttempts, 1, 10);
        config.Routing.RequestTimeoutSeconds = Math.Clamp(config.Routing.RequestTimeoutSeconds, 5, 1800);
        config.Routing.StreamIdleTimeoutSeconds = Math.Clamp(config.Routing.StreamIdleTimeoutSeconds, 5, 1800);
        config.Routing.ConnectTimeoutSeconds = Math.Clamp(config.Routing.ConnectTimeoutSeconds, 2, 300);
        config.Routing.DefaultCooldownSeconds = Math.Clamp(config.Routing.DefaultCooldownSeconds, 1, 3600);
        config.Routing.ServerErrorCooldownSeconds = Math.Clamp(config.Routing.ServerErrorCooldownSeconds, 1, 3600);
        config.Routing.AuthCooldownSeconds = Math.Clamp(config.Routing.AuthCooldownSeconds, 5, 86400);
        config.Routing.MaxCooldownSeconds = Math.Clamp(config.Routing.MaxCooldownSeconds, 1, 86400);
        config.Routing.DefaultMaxOutputTokens = Math.Clamp(config.Routing.DefaultMaxOutputTokens, 1, 200_000);
        config.Routing.CatalogRefreshHours = Math.Clamp(config.Routing.CatalogRefreshHours, 0, 168);

        ClampWeights(config.Weights);
        if (config.Weights is null) config.Weights = new WeightsConfig();
        foreach (var p in config.Profiles)
            if (p.Weights is not null) ClampWeights(p.Weights);
    }

    private static string NormalizeModelRef(string value)
    {
        var v = value.Trim();
        if (v.Contains("::", StringComparison.Ordinal)) return v;
        var slash = v.IndexOf('/');
        // Accept the public "connection/model" form and store the canonical "connection::model" key.
        return slash > 0 ? v.Substring(0, slash) + "::" + v.Substring(slash + 1) : v;
    }

    private static void ClampWeights(WeightsConfig w)
    {
        if (w is null) return;
        w.Free = Math.Clamp(w.Free, 0, 1000);
        w.Task = Math.Clamp(w.Task, 0, 1000);
        w.Quota = Math.Clamp(w.Quota, 0, 1000);
        w.Reliability = Math.Clamp(w.Reliability, 0, 1000);
        w.Speed = Math.Clamp(w.Speed, 0, 1000);
        w.Priority = Math.Clamp(w.Priority, 0, 1000);
        w.Cost = Math.Clamp(w.Cost, 0, 1000);
    }

    public static Result Validate(RouterConfig config)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (config is null)
            return new Result(new List<string> { "Configuration is empty." }, warnings);

        Normalize(config);

        if (!Modes.IsValid(config.Mode))
            errors.Add($"Unknown mode '{config.Mode}'. Allowed: {string.Join(", ", Modes.All)}.");

        if (config.Profiles.Count == 0)
            errors.Add("At least one profile is required.");

        var profileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in config.Profiles)
        {
            if (!IdPattern.IsMatch(p.Id))
                errors.Add($"Profile id '{p.Id}' is invalid (use letters, digits, '.', '_', '-').");
            if (!profileIds.Add(p.Id))
                errors.Add($"Duplicate profile id '{p.Id}'.");
            if (p.Mode is not null && !Modes.IsValid(p.Mode))
                errors.Add($"Profile '{p.Id}': unknown mode '{p.Mode}'.");
            if (p.MaxCostPerRequestUsd is < 0) errors.Add($"Profile '{p.Id}': MaxCostPerRequestUsd must be >= 0.");
            if (p.MonthlyBudgetUsd is < 0) errors.Add($"Profile '{p.Id}': MonthlyBudgetUsd must be >= 0.");
            if (p.AllowPaid && !p.AllowUnknownCost && p.Allowed.Any(g => g.Model == "*"))
                warnings.Add($"Profile '{p.Id}' allows paid models with unknown prices (wildcard grants + AllowPaid). Set AllowUnknownCost=true only if intentional.");
        }

        if (config.FindProfile(config.ActiveProfile) is null)
            errors.Add($"Active profile '{config.ActiveProfile}' does not exist.");

        var connectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in config.Connections)
        {
            if (!IdPattern.IsMatch(c.Id))
                errors.Add($"Connection id '{c.Id}' is invalid (use letters, digits, '.', '_', '-').");
            if (!connectionIds.Add(c.Id))
                errors.Add($"Duplicate connection id '{c.Id}'.");
            if (string.IsNullOrWhiteSpace(c.Name))
                errors.Add($"Connection '{c.Id}': name is required.");
            if (string.IsNullOrWhiteSpace(c.Provider))
                errors.Add($"Connection '{c.Id}': provider is required.");
            if (!Uri.TryCreate(c.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                errors.Add($"Connection '{c.Id}': BaseUrl must be an absolute http(s) URL.");
            else if (uri.Scheme == "http" && !uri.IsLoopback)
                errors.Add($"Connection '{c.Id}': plain http to a remote host is refused (API key protection). Use https or 127.0.0.1.");
            if (!new[] { "bearer", "header", "query", "none" }.Contains(c.AuthType))
                errors.Add($"Connection '{c.Id}': AuthType must be bearer, header, query or none.");
            if (!new[] { "chat", "responses", "anthropic" }.Contains(c.WireApi))
                errors.Add($"Connection '{c.Id}': WireApi must be chat, responses or anthropic.");
            if (c.AuthType == "header" && string.IsNullOrWhiteSpace(c.AuthHeaderName))
                errors.Add($"Connection '{c.Id}': AuthHeaderName is required for header auth.");
            if (c.AuthType == "query" && string.IsNullOrWhiteSpace(c.AuthQueryName))
                errors.Add($"Connection '{c.Id}': AuthQueryName is required for query auth.");
            if (c.Priority is < 0 or > 1000)
                errors.Add($"Connection '{c.Id}': priority must be between 0 and 1000.");
            if (c.AllowedModels.Count == 0 && !c.AllowDiscoveredModels)
                warnings.Add($"Connection '{c.Id}': no allowed models and discovery is off — this connection will not be used.");
            if (c.Headers.Keys.Any(k => k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
                errors.Add($"Connection '{c.Id}': do not put Authorization into Headers; use AuthType/secret instead.");
            foreach (var m in c.AllowedModels.Where(m => m.Contains("::")))
                errors.Add($"Connection '{c.Id}': model '{m}' must not contain '::'.");
        }

        foreach (var p in config.Profiles)
        {
            foreach (var grant in p.Allowed)
            {
                var conn = config.Connections.FirstOrDefault(c => string.Equals(c.Id, grant.Connection, StringComparison.OrdinalIgnoreCase));
                if (conn is null)
                {
                    errors.Add($"Profile '{p.Id}': grant references unknown connection '{grant.Connection}'.");
                    continue;
                }
                if (grant.Model != "*" && !conn.AllowDiscoveredModels &&
                    !conn.AllowedModels.Contains(grant.Model, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"Profile '{p.Id}': model '{grant.Model}' is not in connection '{conn.Id}' allowed list.");
                }
                if (grant.Model != "*" && grant.Model.Contains("::"))
                    errors.Add($"Profile '{p.Id}': grant model '{grant.Model}' must be a bare model id.");
            }
            foreach (var d in p.DeniedConnections)
                if (!connectionIds.Contains(d))
                    warnings.Add($"Profile '{p.Id}': denied connection '{d}' does not exist.");
            foreach (var m in p.ManualModels)
            {
                var parts = m.Split("::", 2);
                if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
                    errors.Add($"Profile '{p.Id}': manual model '{m}' must use the format connection::model.");
                else if (!p.Allows(parts[0], parts[1]))
                    errors.Add($"Profile '{p.Id}': manual model '{m}' is not in the allowed pool.");
            }
            foreach (var grant in p.Allowed.Where(g => g.Model == "*"))
            {
                var conn = config.Connections.FirstOrDefault(c => c.Id.Equals(grant.Connection, StringComparison.OrdinalIgnoreCase));
                if (conn is not null && !conn.AllowDiscoveredModels && conn.AllowedModels.Count == 0)
                    warnings.Add($"Profile '{p.Id}': wildcard grant on '{conn.Id}' matches nothing (no models configured/discovered).");
            }
        }

        foreach (var o in config.ModelOverrides)
        {
            if (!connectionIds.Contains(o.Connection))
                errors.Add($"Model override references unknown connection '{o.Connection}'.");
            if (o.CostInputPerMillion is < 0 || o.CostOutputPerMillion is < 0)
                errors.Add($"Model override '{o.Connection}::{o.Model}': cost must be >= 0.");
            if (o.ContextWindow is <= 0)
                errors.Add($"Model override '{o.Connection}::{o.Model}': context window must be > 0.");
        }

        if (config.Budget.MonthlyLimitUsd is < 0)
            errors.Add("Budget.MonthlyLimitUsd must be >= 0.");
        if (config.Server.Port is < 1 or > 65535)
            errors.Add("Server.Port must be between 1 and 65535.");
        if (!System.Net.IPAddress.TryParse(config.Server.Host, out _) && !config.Server.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            errors.Add("Server.Host must be an IP address or 'localhost'.");
        if (config.Server.AllowLan && config.Server.Host is "127.0.0.1" or "localhost")
            warnings.Add("AllowLan is on but Host is loopback; LAN clients cannot connect until Host is 0.0.0.0.");

        return new Result(errors, warnings);
    }
}
