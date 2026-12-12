using LightRouter.Api;
using LightRouter.Configuration;
using LightRouter.Models;

namespace LightRouter.Routing;

public sealed class Candidate
{
    public required ModelDescriptor Model { get; init; }
    public double Score { get; set; }
    public int Tier { get; set; }
    public decimal? EstimatedCost { get; set; }
    public int MaxOutputTokens { get; set; }
    public Dictionary<string, double> Components { get; } = new();
}

public sealed class RoutingPlan
{
    public required string Mode { get; init; }
    public required string ProfileId { get; init; }
    public TaskCategory Category { get; init; }
    public IReadOnlyList<Candidate> Candidates { get; set; } = Array.Empty<Candidate>();
    public IReadOnlyList<string> Exclusions { get; set; } = Array.Empty<string>();
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int ErrorStatus { get; set; } = 404;
    public bool CostBlocked { get; set; }
    /// <summary>True when candidates come from the user's ordered fallback chain:
    /// every chain entry is tried on all its accounts before moving to the next entry,
    /// and the dispatcher's MaxAttempts cap does not cut the chain short.</summary>
    public bool ChainActive { get; set; }

    public Candidate? Best => Candidates.Count > 0 ? Candidates[0] : null;
}

/// <summary>
/// Pure routing decision: hard filters first (pool, mode, capabilities, quotas, cooldown, cost),
/// then weighted scoring. No LLM is involved.
/// </summary>
public sealed class RoutingEngine
{
    private readonly ModelRegistry _registry;
    private readonly RuntimeRegistry _runtime;
    private readonly CostFirewall _firewall;

    public RoutingEngine(ModelRegistry registry, RuntimeRegistry runtime, CostFirewall firewall)
    {
        _registry = registry;
        _runtime = runtime;
        _firewall = firewall;
    }

    public RoutingPlan Build(RouterConfig config, ProfileConfig profile, string mode, ChatRequirements req,
        decimal globalMonthSpent, decimal profileMonthSpent)
    {
        var plan = new RoutingPlan { Mode = mode, ProfileId = profile.Id, Category = req.Category };
        var exclusions = new List<string>();
        bool costBlocked = false;
        bool hasExplicit = !string.IsNullOrWhiteSpace(req.RequestedModel) &&
                           !req.RequestedModel.Equals("auto", StringComparison.OrdinalIgnoreCase);

        ModelDescriptor? explicitModel = null;
        if (hasExplicit)
        {
            var resolution = _registry.Resolve(req.RequestedModel);
            if (resolution.IsAuto)
            {
                hasExplicit = false; // e.g. "lightrouter/auto" from an OpenCode provider prefix
            }
            else if (resolution.Error is not null)
            {
                plan.ErrorCode = "model_not_found";
                plan.ErrorStatus = 404;
                plan.ErrorMessage = resolution.Error + " The router never routes outside the configured registry.";
                return plan;
            }
            else if (resolution.Model is null)
            {
                plan.ErrorCode = "model_not_found";
                plan.ErrorStatus = 404;
                plan.ErrorMessage = "Requested model could not be resolved.";
                return plan;
            }
            else
            {
                explicitModel = resolution.Model;
                if (!IsAllowed(config, profile, explicitModel))
                {
                    plan.ErrorCode = "model_not_in_pool";
                    plan.ErrorStatus = 403;
                    plan.ErrorMessage =
                        $"Model '{explicitModel.PublicId}' is not allowed by profile '{profile.Id}'. " +
                        "Add it to the profile pool in the Routing panel first.";
                    return plan;
                }
                if (mode == Modes.Manual && !profile.ManualModels.Contains(explicitModel.Key, StringComparer.OrdinalIgnoreCase))
                {
                    plan.ErrorCode = "model_not_in_pool";
                    plan.ErrorStatus = 403;
                    plan.ErrorMessage =
                        $"MANUAL mode uses only manually pinned models; '{explicitModel.PublicId}' is not pinned for profile '{profile.Id}'.";
                    return plan;
                }
            }
        }

        if (mode == Modes.Manual && profile.ManualModels.Count == 0 && !hasExplicit)
        {
            plan.ErrorCode = "manual_pool_empty";
            plan.ErrorStatus = 400;
            plan.ErrorMessage = $"MANUAL mode: profile '{profile.Id}' has no pinned models. Pin models in the panel.";
            return plan;
        }

        var weights = profile.Weights ?? config.Weights;
        var gathered = new List<Candidate>();
        // Reasons of otherwise-eligible models excluded only by cooldown (all hard
        // filters before the cooldown check already passed for it). Every such
        // candidate/connection is counted so the client-facing message can state
        // exactly what was audited; the dominant reason only picks the error code.
        var coolingReasons = new List<string>();
        var coolingConnections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connections = config.Connections.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var model in _registry.All)
        {
            if (explicitModel is not null && !string.Equals(model.Key, explicitModel.Key, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!model.Enabled)
            {
                Exclude(exclusions, model, "model disabled");
                continue;
            }

            if (!connections.TryGetValue(model.ConnectionId, out var conn))
            {
                Exclude(exclusions, model, "connection not found in config");
                continue;
            }
            if (!conn.Enabled)
            {
                Exclude(exclusions, model, "connection disabled");
                continue;
            }

            if (!IsAllowed(config, profile, model))
            {
                Exclude(exclusions, model, "not in profile pool");
                continue;
            }

            if (mode == Modes.Manual &&
                !profile.ManualModels.Contains(model.Key, StringComparer.OrdinalIgnoreCase))
            {
                Exclude(exclusions, model, "not pinned for MANUAL mode");
                continue;
            }

            if (req.NeedsTools && model.SupportsTools != true &&
                !(model.SupportsTools is null && config.Routing.AssumeToolsWhenUnknown))
            {
                Exclude(exclusions, model, "no tool calling support");
                continue;
            }
            if (req.NeedsVision && model.SupportsVision != true &&
                !(model.SupportsVision is null && config.Routing.AssumeVisionWhenUnknown))
            {
                Exclude(exclusions, model, "no vision support");
                continue;
            }
            if (req.NeedsJsonMode && model.SupportsJsonMode == false)
            {
                Exclude(exclusions, model, "no JSON mode support");
                continue;
            }
            if (req.NeedsStreaming && model.SupportsStreaming == false)
            {
                Exclude(exclusions, model, "no streaming support");
                continue;
            }

            if (model.ContextWindow is int ctx && req.EstimatedPromptTokens > ctx * 0.9)
            {
                Exclude(exclusions, model, $"prompt too large for context window ({ctx})");
                continue;
            }

            if (_runtime.IsCooling(model.ConnectionId, model.Key, out var remaining, out var cooldownReason))
            {
                Exclude(exclusions, model, $"cooling down {Math.Ceiling(remaining.TotalSeconds):0}s ({cooldownReason})");
                coolingReasons.Add(cooldownReason ?? "cooldown");
                coolingConnections.Add(model.ConnectionId);
                continue;
            }

            var runtime = _runtime.GetConnection(model.ConnectionId);
            if (runtime is not null && !_runtime.HasCapacity(runtime, out var capacityReason))
            {
                Exclude(exclusions, model, capacityReason ?? "local quota exhausted");
                continue;
            }

            var cost = _firewall.Evaluate(model, mode, profile, config.Budget, globalMonthSpent, profileMonthSpent,
                req.EstimatedPromptTokens, req.MaxOutputTokens);
            if (!cost.Allowed)
            {
                costBlocked = true;
                Exclude(exclusions, model, cost.Reason ?? "cost firewall blocked");
                continue;
            }

            int effectiveMax = req.MaxOutputTokens;
            if (model.ContextWindow is int cw && cw > req.EstimatedPromptTokens + 64)
                effectiveMax = Math.Min(effectiveMax, cw - req.EstimatedPromptTokens);

            gathered.Add(new Candidate
            {
                Model = model,
                Tier = cost.Tier,
                EstimatedCost = cost.EstimatedCost,
                MaxOutputTokens = Math.Max(64, effectiveMax)
            });
        }

        plan.Exclusions = exclusions.Take(80).ToArray();
        plan.CostBlocked = costBlocked;

        if (gathered.Count == 0)
        {
            if (!costBlocked && coolingReasons.Count > 0)
            {
                // Every otherwise-eligible model is on cooldown (typically an account
                // limit just hit). Say so decoded instead of a bare 404, with the audit
                // counts of the whole selected set. Provider cooldown reasons stay in
                // the log/stats exclusions; the API caller gets only LightRouter's text.
                var dominantReason = PickDominantCoolingReason(coolingReasons);
                int httpStatus = ExtractHttpStatus(dominantReason) ?? 429;
                var info = OpenAiErrors.Classify(httpStatus, dominantReason);
                plan.ErrorCode = info.Code == "unknown" ? "cooling_down" : info.Code;
                plan.ErrorStatus = httpStatus is 402 or 429 ? httpStatus : 503;
                plan.ErrorMessage = OpenAiErrors.RouterAllCoolingText(info, coolingReasons.Count, coolingConnections.Count);
                return plan;
            }
            plan.ErrorCode = costBlocked ? "cost_firewall" : "no_eligible_model";
            plan.ErrorStatus = costBlocked ? 402 : 404;
            plan.ErrorMessage = BuildEmptyMessage(profile, mode, req, exclusions, costBlocked);
            return plan;
        }

        Score(gathered, weights, req);

        if (explicitModel is null && config.FallbackChain.Count > 0)
        {
            var chained = gathered
                .Select(c => (Candidate: c, Index: ChainIndexOf(config, c.Model)))
                .Where(x => x.Index >= 0)
                .OrderBy(x => x.Index)
                .ThenBy(x => x.Candidate, Comparer<Candidate>.Create(CompareCandidates))
                .Select(x => x.Candidate)
                .ToList();
            if (chained.Count == 0)
            {
                plan.ErrorCode = "chain_no_eligible_model";
                plan.ErrorStatus = 404;
                plan.ErrorMessage =
                    $"None of the models in your fallback chain ({string.Join(", ", config.FallbackChain.Take(6))}) " +
                    "is currently eligible (unavailable on all accounts, cooling down, or blocked by the cost firewall).";
                return plan;
            }
            plan.ChainActive = true;
            plan.Candidates = chained;
            return plan;
        }

        gathered.Sort(CompareCandidates);
        plan.Candidates = gathered;
        return plan;
    }

    /// <summary>Index of the first fallback-chain entry matching the model, or -1.
    /// Entries may be a bare model id (matches on every connection/account), a
    /// "connection::model" key, or a "connection/model" public id.</summary>
    public static int ChainIndexOf(RouterConfig config, ModelDescriptor model)
    {
        for (int i = 0; i < config.FallbackChain.Count; i++)
        {
            var entry = config.FallbackChain[i].Trim();
            if (entry.Contains("::", StringComparison.Ordinal))
            {
                if (string.Equals(entry, model.Key, StringComparison.OrdinalIgnoreCase)) return i;
            }
            else if (string.Equals(entry, model.ModelId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(entry, model.PublicId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private void Score(List<Candidate> candidates, WeightsConfig weights, ChatRequirements req)
    {
        int minPriority = candidates.Min(c => c.Model.Priority);
        int maxPriority = candidates.Max(c => c.Model.Priority);
        decimal minCost = 0m, maxCost = 0m;
        var costs = candidates.Where(c => c.EstimatedCost is > 0).Select(c => c.EstimatedCost!.Value).ToArray();
        if (costs.Length > 0)
        {
            minCost = costs.Min();
            maxCost = costs.Max();
        }

        double totalWeight = Math.Max(1, weights.Free + weights.Task + weights.Quota + weights.Reliability +
                                         weights.Speed + weights.Priority + weights.Cost);

        foreach (var c in candidates)
        {
            var m = c.Model;
            double freeScore = m.Free == FreeStatus.Free ? 1 : m.Free == FreeStatus.Paid ? 0 : 0.5;
            double taskScore = TaskScore(m, req.Category);
            double quotaScore = _runtime.QuotaScore(m.ConnectionId);
            double reliability = _runtime.Reliability(m.Key);
            double speed = _runtime.SpeedScore(m.Key);
            double priority = maxPriority == minPriority ? 0.5 : (double)(m.Priority - minPriority) / (maxPriority - minPriority);
            double costScore;
            if (c.EstimatedCost is null) costScore = 0.5;
            else if (c.EstimatedCost == 0m) costScore = 1.0;
            else if (maxCost <= minCost) costScore = 0.75;
            else costScore = Math.Clamp(1.0 - (double)((c.EstimatedCost.Value - minCost) / (maxCost - minCost)), 0, 1);

            c.Components["free"] = Math.Round(freeScore * weights.Free, 2);
            c.Components["task"] = Math.Round(taskScore * weights.Task, 2);
            c.Components["quota"] = Math.Round(quotaScore * weights.Quota, 2);
            c.Components["reliability"] = Math.Round(reliability * weights.Reliability, 2);
            c.Components["speed"] = Math.Round(speed * weights.Speed, 2);
            c.Components["priority"] = Math.Round(priority * weights.Priority, 2);
            c.Components["cost"] = Math.Round(costScore * weights.Cost, 2);

            var raw = freeScore * weights.Free + taskScore * weights.Task + quotaScore * weights.Quota +
                      reliability * weights.Reliability + speed * weights.Speed + priority * weights.Priority +
                      costScore * weights.Cost;

            c.Score = Math.Round(raw / totalWeight * 100, 2);
        }
    }

    private static int CompareCandidates(Candidate a, Candidate b)
    {
        var tier = a.Tier.CompareTo(b.Tier);
        if (tier != 0) return tier;
        var score = b.Score.CompareTo(a.Score);
        if (score != 0) return score;
        var priority = b.Model.Priority.CompareTo(a.Model.Priority);
        if (priority != 0) return priority;
        return string.CompareOrdinal(a.Model.PublicId, b.Model.PublicId);
    }

    private static double TaskScore(ModelDescriptor m, TaskCategory category)
    {
        var tag = TaskClassifier.Tag(category);
        if (m.MatchesTag(tag)) return 1.0;
        if (category == TaskCategory.Vision && m.SupportsVision == true) return 1.0;
        if (category == TaskCategory.Simple && m.MatchesTag("fast")) return 0.9;
        if (m.Tags.Count == 0) return 0.5;
        if (m.MatchesTag("general") || m.MatchesTag("chat")) return 0.6;
        return 0.25;
    }

    /// <summary>Most client-relevant cooldown reason: quota/payment problems outrank
    /// transient rate limits and server errors, so the error code describes why the
    /// selected set is unavailable as a whole rather than whichever model came first.</summary>
    private static string PickDominantCoolingReason(List<string> reasons)
    {
        var best = reasons[0];
        var bestScore = CoolingSeverity(best);
        foreach (var reason in reasons.Skip(1))
        {
            var score = CoolingSeverity(reason);
            if (score > bestScore)
            {
                best = reason;
                bestScore = score;
            }
        }
        return best;

        static int CoolingSeverity(string reason)
        {
            var info = OpenAiErrors.Classify(ExtractHttpStatus(reason) ?? 429, reason);
            return info.Code switch
            {
                "limit_exceeded" => 100,
                "no_money" => 90,
                "bad_key" => 80,
                "forbidden" => 70,
                "region_blocked" => 60,
                "rate_limited" => 50,
                "timeout" => 40,
                "network" => 30,
                "server_error" => 20,
                "no_model" => 10,
                _ => 0
            };
        }
    }

    private static string BuildEmptyMessage(ProfileConfig profile, string mode, ChatRequirements req,
        List<string> exclusions, bool costBlocked)
    {
        var head = costBlocked
            ? $"No model allowed by profile '{profile.Id}' passed the cost firewall in {mode} mode."
            : $"No eligible model in profile '{profile.Id}' for a {TaskClassifier.Tag(req.Category)} request in {mode} mode.";
        if (exclusions.Count == 0)
            return head + " The profile pool is empty; add connection/model grants in the Routing panel.";
        // Exclusion reasons can embed raw provider cooldown text in parentheses; the
        // full list stays available internally, but the API caller gets only the
        // LightRouter-side part of each reason.
        return head + " Top reasons: " + string.Join("; ", exclusions.Take(4).Select(StripProviderDetail));
    }

    private static string StripProviderDetail(string exclusion)
    {
        int open = exclusion.IndexOf('(');
        if (open < 0) return exclusion;
        int close = exclusion.LastIndexOf(')');
        return close > open
            ? exclusion[..open].TrimEnd() + exclusion[(close + 1)..]
            : exclusion[..open].TrimEnd();
    }

    private static bool IsAllowed(RouterConfig config, ProfileConfig profile, ModelDescriptor model)
    {
        // A non-empty fallback chain IS the user's selection: it applies on
        // every account (even if per-connection checkboxes do not include the
        // model) and replaces the EnabledModels/profile allowlist.
        if (config.FallbackChain.Count > 0)
            return ChainIndexOf(config, model) >= 0;
        if (config.EnabledModels.Count > 0)
        {
            return config.EnabledModels.Any(x =>
                string.Equals(x, model.Key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x, model.ConnectionId + "::*", StringComparison.OrdinalIgnoreCase));
        }
        return profile.Allows(model.ConnectionId, model.ModelId);
    }

    private static void Exclude(List<string> list, ModelDescriptor m, string reason)
    {
        if (list.Count < 80) list.Add($"{m.PublicId}: {reason}");
    }

    private static int? ExtractHttpStatus(string reason)
    {
        int i = reason.IndexOf("HTTP ", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        int start = i + 5;
        int value = 0;
        var read = 0;
        while (start + read < reason.Length && char.IsDigit(reason[start + read]) && read < 3)
        {
            value = value * 10 + (reason[start + read] - '0');
            read++;
        }
        return read == 3 ? value : null;
    }
}
