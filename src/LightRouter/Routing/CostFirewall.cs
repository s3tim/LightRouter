using LightRouter.Configuration;
using LightRouter.Models;

namespace LightRouter.Routing;

public sealed record CostDecision(bool Allowed, int Tier, decimal? EstimatedCost, string? Reason);

/// <summary>
/// Hard cost gate evaluated for every candidate and again immediately before each send.
/// In ZERO COST mode a model is usable only when it is known to be free; unknown price = denied.
/// </summary>
public sealed class CostFirewall
{
    public CostDecision Evaluate(ModelDescriptor model, string mode, ProfileConfig profile, BudgetConfig budget,
        decimal globalMonthSpent, decimal profileMonthSpent, int promptTokens, int maxOutputTokens)
    {
        var estimated = model.EstimateCost(promptTokens, maxOutputTokens);

        if (model.Free == FreeStatus.Free)
            return new CostDecision(true, 0, estimated ?? 0m, null);

        if (mode == Modes.ZeroCost)
            return new CostDecision(false, 1, estimated,
                model.Free == FreeStatus.Unknown
                    ? "ZERO COST: price unknown, request denied"
                    : "ZERO COST: paid model blocked");

        if (!profile.AllowPaid)
            return new CostDecision(false, 1, estimated,
                model.Free == FreeStatus.Unknown
                    ? "ZERO COST-like policy: price unknown and paid access is off"
                    : "paid models are not allowed in this profile");

        if (estimated is null && !profile.AllowUnknownCost)
            return new CostDecision(false, 1, null, "price unknown; set AllowUnknownCost to permit");

        if (profile.MaxCostPerRequestUsd is decimal cap && (estimated ?? 0m) > cap)
            return new CostDecision(false, 1, estimated,
                $"estimated request cost {estimated:0.######} USD exceeds profile cap {cap:0.######} USD");

        if (budget.Enforce && budget.MonthlyLimitUsd is decimal limit && limit > 0 &&
            globalMonthSpent + (estimated ?? 0m) > limit)
            return new CostDecision(false, 1, estimated,
                $"monthly budget would be exceeded ({globalMonthSpent:0.####}/{limit:0.####} USD)");

        if (profile.MonthlyBudgetUsd is decimal profileLimit && profileLimit > 0 &&
            profileMonthSpent + (estimated ?? 0m) > profileLimit)
            return new CostDecision(false, 1, estimated,
                $"profile budget would be exceeded ({profileMonthSpent:0.####}/{profileLimit:0.####} USD)");

        return new CostDecision(true, 1, estimated, null);
    }
}
