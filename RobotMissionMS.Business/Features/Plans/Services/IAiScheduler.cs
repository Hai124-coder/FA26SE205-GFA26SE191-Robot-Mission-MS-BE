using RobotMissionMS.Business.Features.Plans.DTOs;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>The AI scheduler over HTTP (contracts/ai-api.md).</summary>
public interface IAiScheduler
{
    /// <summary>False when no address is configured: plans come from the fallback and no AI_DOWN incident is raised.</summary>
    bool Enabled { get; }

    /// <summary>Null when the AI is down, too slow or answers something unreadable: the fallback plans instead.</summary>
    Task<AiPlanReply?> PlanAsync(AiPlanRequest request, CancellationToken cancellationToken = default);
}

/// <summary>aiDownIncident() of engine.js: one open AI_DOWN incident while the AI does not answer.</summary>
public interface IAiDownReporter
{
    Task ReportAsync(CancellationToken cancellationToken = default);

    /// <summary>The AI gave a usable plan again: the open AI_DOWN incident closes.</summary>
    Task RecoveredAsync(CancellationToken cancellationToken = default);
}
