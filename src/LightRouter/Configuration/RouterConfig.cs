namespace LightRouter.Configuration;

/// <summary>
/// Persistent router configuration. Everything that can be edited in the panel lives here.
/// Secrets are never stored in this file: connection API keys live in the DPAPI vault,
/// client/admin tokens are stored as SHA-256 hashes.
/// </summary>
public sealed class RouterConfig
{
    public int Version { get; set; } = 1;
    public ServerConfig Server { get; set; } = new();
    public string Mode { get; set; } = Modes.ZeroCost;
    public string ActiveProfile { get; set; } = "free-first";
    public List<ProfileConfig> Profiles { get; set; } = new();
    public List<ConnectionConfig> Connections { get; set; } = new();
    public WeightsConfig Weights { get; set; } = new();
    public RoutingConfig Routing { get; set; } = new();
    public BudgetConfig Budget { get; set; } = new();
    public List<ModelOverride> ModelOverrides { get; set; } = new();
    /// <summary>Global traffic allowlist of model keys ("conn::model" or "conn::*" for all models of a connection).
    /// When empty, the active profile pool is used instead.</summary>
    public List<string> EnabledModels { get; set; } = new();
    /// <summary>Ordered fallback chain for auto requests. Each entry is a bare model id
    /// (tried on every connection that offers it, in order) or a full "connection::model" key /
    /// "connection/model" public id. When non-empty it takes precedence over scoring:
    /// entry 1 on all accounts, then entry 2 on all accounts, and so on.</summary>
    public List<string> FallbackChain { get; set; } = new();
    public string? UpdatedAt { get; set; }

    public ProfileConfig? FindProfile(string? id) =>
        Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public RouterConfig Clone() =>
        JsonDefaults.FromJson<RouterConfig>(JsonDefaults.ToJson(this))!;

    public static RouterConfig CreateDefault() => new()
    {
        Profiles =
        {
            new ProfileConfig
            {
                Id = "free-first",
                Name = "Free First",
                Description = "Only free models that you explicitly allow in this profile.",
                AllowPaid = false,
                Allowed = new List<ModelGrant>()
            }
        },
        Connections = new List<ConnectionConfig>(),
        Mode = Modes.ZeroCost,
        ActiveProfile = "free-first"
    };
}

public sealed class ServerConfig
{
    /// <summary>Bind address. Loopback by default.</summary>
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 18787;
    /// <summary>Allow binding to LAN. Off by default; admin password is still required.</summary>
    public bool AllowLan { get; set; }
    public bool RequireClientKey { get; set; } = true;
    /// <summary>Require the admin password to open the panel. Off by default: loopback only.</summary>
    public bool RequireAdminPassword { get; set; }
    /// <summary>SHA-256 (hex) of the primary local client API key. Empty means "not generated yet".
    /// Kept in sync with the primary entry of <see cref="ClientKeys"/> for compatibility.</summary>
    public string ClientKeySha256 { get; set; } = "";
    /// <summary>All accepted LightRouter client API keys as SHA-256 hex hashes (never plaintext).
    /// The entry matching <see cref="ClientKeySha256"/> is the primary key: its plaintext lives in
    /// the DPAPI vault and it cannot be deleted from the panel, so the panel can never lock itself out.</summary>
    public List<ClientKeyRecord> ClientKeys { get; set; } = new();
    /// <summary>SHA-256 (hex) of the simple admin password used to open the panel.</summary>
    public string AdminPasswordHash { get; set; } = "";
    public long MaxRequestBytes { get; set; } = 32 * 1024 * 1024;
    public int MaxConcurrentRequests { get; set; } = 12;
    public int ShutdownTimeoutSeconds { get; set; } = 5;
}

public static class Modes
{
    public const string ZeroCost = "zero_cost";
    public const string FreeFirst = "free_first";
    public const string Balanced = "balanced";
    public const string Manual = "manual";

    public static readonly string[] All = { ZeroCost, FreeFirst, Balanced, Manual };

    public static bool IsValid(string? mode) =>
        mode is not null && All.Contains(mode, StringComparer.OrdinalIgnoreCase);
}

public sealed class ProfileConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Optional per-profile mode override. Null means "use global mode".</summary>
    public string? Mode { get; set; }
    /// <summary>Explicit permission to use paid models (FREE_FIRST/BALANCED/MANUAL only).</summary>
    public bool AllowPaid { get; set; }
    /// <summary>Allow paid models whose price is unknown. Off by default (never guess cost).</summary>
    public bool AllowUnknownCost { get; set; }
    public decimal? MaxCostPerRequestUsd { get; set; }
    public decimal? MonthlyBudgetUsd { get; set; }
    /// <summary>The pool: the only connection/model pairs this profile may use.</summary>
    public List<ModelGrant> Allowed { get; set; } = new();
    public List<string> DeniedConnections { get; set; } = new();
    /// <summary>Explicit manual picks (format "connection::model") used by MANUAL mode.</summary>
    public List<string> ManualModels { get; set; } = new();
    public WeightsConfig? Weights { get; set; }

    public bool Allows(string connectionId, string modelId)
    {
        if (DeniedConnections.Any(d => string.Equals(d, connectionId, StringComparison.OrdinalIgnoreCase)))
            return false;
        return Allowed.Any(g =>
            string.Equals(g.Connection, connectionId, StringComparison.OrdinalIgnoreCase) &&
            (g.Model == "*" || string.Equals(g.Model, modelId, StringComparison.OrdinalIgnoreCase)));
    }
}

public sealed class ModelGrant
{
    public string Connection { get; set; } = "";
    public string Model { get; set; } = "*";
}

public sealed class ConnectionConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Provider { get; set; } = "";
    /// <summary>e.g. https://openrouter.ai/api/v1 . Any OpenAI-compatible base URL works.</summary>
    public string BaseUrl { get; set; } = "";
    public string ChatPath { get; set; } = "/chat/completions";
    public string ModelsPath { get; set; } = "/models";
    /// <summary>Upstream wire protocol: "chat" (OpenAI Chat Completions, default),
    /// "responses" (OpenAI Responses API) or "anthropic" (Anthropic Messages API);
    /// the router translates requests and SSE responses.</summary>
    public string WireApi { get; set; } = "chat";
    /// <summary>Optional text prepended to the Anthropic system prompt (e.g. a gateway client marker).</summary>
    public string? SystemPromptPrefix { get; set; }
    /// <summary>bearer | header | query | none</summary>
    public string AuthType { get; set; } = "bearer";
    public string? AuthHeaderName { get; set; }
    public string? AuthQueryName { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new();
    /// <summary>Models the user explicitly allowed on this connection. "*" = all discovered models.</summary>
    public List<string> AllowedModels { get; set; } = new();
    /// <summary>Include models returned by the provider catalog endpoint.</summary>
    public bool AllowDiscoveredModels { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Higher priority wins when other scores are equal.</summary>
    public int Priority { get; set; } = 100;
    public ConnectionLimits Limits { get; set; } = new();
    public string? Notes { get; set; }

    public string SecretRef => "connection:" + Id;
}

public sealed class ConnectionLimits
{
    public int? RequestsPerMinute { get; set; }
    public int? RequestsPerDay { get; set; }
    /// <summary>Declared monthly allowance used by the cost firewall (USD). Null = unknown.</summary>
    public decimal? MonthlyCostLimitUsd { get; set; }
    public int? MaxConcurrentRequests { get; set; }
    public int CooldownSeconds { get; set; } = 60;
}

public sealed class WeightsConfig
{
    public double Free { get; set; } = 60;
    public double Task { get; set; } = 15;
    public double Quota { get; set; } = 10;
    public double Reliability { get; set; } = 8;
    public double Speed { get; set; } = 4;
    public double Priority { get; set; } = 6;
    public double Cost { get; set; } = 25;
}

public sealed class RoutingConfig
{
    public int MaxAttempts { get; set; } = 3;
    public int RequestTimeoutSeconds { get; set; } = 180;
    public int StreamIdleTimeoutSeconds { get; set; } = 120;
    public int ConnectTimeoutSeconds { get; set; } = 20;
    public int DefaultCooldownSeconds { get; set; } = 60;
    public int ServerErrorCooldownSeconds { get; set; } = 20;
    public int AuthCooldownSeconds { get; set; } = 300;
    public int MaxCooldownSeconds { get; set; } = 900;
    public bool AssumeToolsWhenUnknown { get; set; } = true;
    public bool AssumeVisionWhenUnknown { get; set; }
    public int DefaultMaxOutputTokens { get; set; } = 1024;
    public int CatalogRefreshHours { get; set; } = 6;
}

public sealed class BudgetConfig
{
    /// <summary>Monthly spend cap in USD. 0 or null = no cap.</summary>
    public decimal? MonthlyLimitUsd { get; set; }
    /// <summary>When true the cost firewall blocks paid requests that would exceed the cap.</summary>
    public bool Enforce { get; set; } = true;
}

/// <summary>One accepted LightRouter client API key, stored only as its SHA-256 hex hash.</summary>
public sealed class ClientKeyRecord
{
    public string Hash { get; set; } = "";
    public string? Label { get; set; }
    public string? CreatedAt { get; set; }
}

/// <summary>Manual model metadata overrides (used when the provider does not publish it).</summary>
public sealed class ModelOverride
{
    public string Connection { get; set; } = "";
    public string Model { get; set; } = "*";
    public bool? Free { get; set; }
    public decimal? CostInputPerMillion { get; set; }
    public decimal? CostOutputPerMillion { get; set; }
    public int? ContextWindow { get; set; }
    public bool? Vision { get; set; }
    public bool? Tools { get; set; }
    public bool? Streaming { get; set; }
    public bool? JsonMode { get; set; }
    public int? Priority { get; set; }
    public List<string>? Tags { get; set; }
    public bool? Enabled { get; set; }
}

public enum FreeStatus
{
    Unknown = 0,
    Free = 1,
    Paid = 2
}
