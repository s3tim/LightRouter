using LightRouter.Configuration;

namespace LightRouter.Models;

public sealed class ModelDescriptor
{
    public required string ConnectionId { get; init; }
    public required string Provider { get; init; }
    public required string ModelId { get; init; }
    public string? DisplayName { get; init; }

    public string Key => ConnectionId + "::" + ModelId;
    public string PublicId => ModelId.StartsWith(ConnectionId + "/", StringComparison.OrdinalIgnoreCase)
        ? ModelId
        : ConnectionId + "/" + ModelId;

    public decimal? CostInputPerMillion { get; init; }
    public decimal? CostOutputPerMillion { get; init; }
    public FreeStatus Free { get; init; } = FreeStatus.Unknown;
    public int? ContextWindow { get; init; }
    public bool? SupportsVision { get; init; }
    public bool? SupportsTools { get; init; }
    public bool? SupportsStreaming { get; init; }
    public bool? SupportsJsonMode { get; init; }
    public int Priority { get; init; } = 100;
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string Source { get; init; } = "config";

    public bool IsFree => Free == FreeStatus.Free;
    public bool IsPaid => Free == FreeStatus.Paid;
    public bool IsFreeKnown => Free != FreeStatus.Unknown;

    /// <summary>Returns null when the price is not known; never invents a cost.</summary>
    public decimal? EstimateCost(int promptTokens, int completionTokens)
    {
        if (Free == FreeStatus.Free) return 0m;
        if (CostInputPerMillion is null || CostOutputPerMillion is null) return null;
        var cost = (promptTokens * CostInputPerMillion.Value + completionTokens * CostOutputPerMillion.Value) / 1_000_000m;
        return decimal.Round(cost, 8, MidpointRounding.AwayFromZero);
    }

    public bool MatchesTag(string tag) =>
        Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
}

public sealed class DiscoveredModel
{
    public string Id { get; set; } = "";
    public decimal? CostInputPerMillion { get; set; }
    public decimal? CostOutputPerMillion { get; set; }
    public int? ContextWindow { get; set; }
    public bool? Vision { get; set; }
    public bool? Tools { get; set; }
    public bool? JsonMode { get; set; }
    public List<string> Tags { get; set; } = new();
}

public sealed class CatalogState
{
    public List<DiscoveredModel> Models { get; set; } = new();
    public DateTimeOffset? LastRefresh { get; set; }
    public string? LastError { get; set; }
    public bool Supported { get; set; } = true;

    public CatalogState Clone() => new()
    {
        Models = Models.Select(m => new DiscoveredModel
        {
            Id = m.Id,
            CostInputPerMillion = m.CostInputPerMillion,
            CostOutputPerMillion = m.CostOutputPerMillion,
            ContextWindow = m.ContextWindow,
            Vision = m.Vision,
            Tools = m.Tools,
            JsonMode = m.JsonMode,
            Tags = new List<string>(m.Tags)
        }).ToList(),
        LastRefresh = LastRefresh,
        LastError = LastError,
        Supported = Supported
    };
}

public sealed record RefreshResult(string ConnectionId, bool Ok, int Models, string? Error);
