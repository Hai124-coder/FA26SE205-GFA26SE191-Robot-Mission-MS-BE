namespace RobotMissionMS.Business.Features.Plans.Services;

using RobotMissionMS.DataAccess.Entities;

/// <summary>
/// The draft an Operator was looking at when they pressed a button, sent back in If-Match as "L-123.2". A new draft starts at number 1
/// again, so the number alone cannot tell a draft made again by the system from the one on the screen: the plan code is part of it.
/// </summary>
public sealed record PlanVersion(string? PlanCode, long Number)
{
    public static PlanVersion Of(DispatchPlan plan) => new(plan.PlanCode, plan.Version);

    /// <summary>"L-123.2", or only the number for the current draft. Null: not a version.</summary>
    public static PlanVersion? Parse(string text)
    {
        var dot = text.LastIndexOf('.');
        if (!long.TryParse(text[(dot + 1)..], out var number) || number <= 0) return null;
        return dot < 0 ? new PlanVersion(null, number) : dot == 0 ? null : new PlanVersion(text[..dot], number);
    }

    public bool Matches(DispatchPlan plan) => plan.Version == Number && (PlanCode is null || plan.PlanCode == PlanCode);
    public override string ToString() => PlanCode is null ? Number.ToString() : $"{PlanCode}.{Number}";
}
