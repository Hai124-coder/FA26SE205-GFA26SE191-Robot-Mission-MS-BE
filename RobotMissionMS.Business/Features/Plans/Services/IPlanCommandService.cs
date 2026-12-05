namespace RobotMissionMS.Business.Features.Plans.Services;

using RobotMissionMS.Business.Features.Plans.DTOs;

public interface IPlanCommandService
{
    /// <summary>Replaces the draft of the floor with a new one (fallback algorithm, BR-15). userId null: made by the system.</summary>
    Task<PlanCommandResult> CreateFallbackAsync(Guid? userId, string floor, CancellationToken cancellationToken = default, string? reason = null);

    /// <summary>Same as CreateFallbackAsync, but asks the AI scheduler first; AI off, down or too slow → fallback algorithm.</summary>
    Task<PlanCommandResult> CreatePlanAsync(Guid? userId, string floor, CancellationToken cancellationToken = default, string? reason = null);

    /// <summary>Plans again when the floor has a draft, or drops the draft when nothing waits. With a mission: only when the draft contains it.</summary>
    Task RefreshDraftAsync(Guid userId, string floor, string reason, Guid? missionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// A robot became free (autoDraft of engine.js): drafts a plan when missions of its type wait on its floor. A draft with manual
    /// edits is kept (BR-14) and only an event tells the Operator.
    /// </summary>
    Task AutoDraftAsync(Guid robotId, CancellationToken cancellationToken = default);
    Task<PlanCommandResult> ReassignTaskAsync(Guid userId, string floor, Guid taskId, Guid? robotId, long version, CancellationToken cancellationToken = default);
    Task<PlanCommandResult> ChangeTaskPriorityAsync(Guid userId, string floor, Guid taskId, string priority, long version, CancellationToken cancellationToken = default);
    Task<PlanCommandResult> RemoveTripAsync(Guid userId, string floor, Guid robotId, long version, CancellationToken cancellationToken = default);

    /// <summary>Succeeds with a null plan when the floor has no draft.</summary>
    Task<PlanCommandResult> DiscardCurrentAsync(Guid userId, string floor, long? version, CancellationToken cancellationToken = default);

    /// <summary>PlanStale: a robot is no longer ready; the draft was made again and PlanId is the new draft (or null when none).</summary>
    Task<PlanCommandResult> ReleaseCurrentAsync(Guid userId, string floor, long version, CancellationToken cancellationToken = default);
}

public sealed class PlanCommandResult
{
    private PlanCommandResult(Guid? planId, PlanCommandError? error, string? robotCode = null, int slots = 0) { PlanId = planId; Error = error; RobotCode = robotCode; Slots = slots; }
    public Guid? PlanId { get; }
    public PlanCommandError? Error { get; }
    /// <summary>The robot an error is about.</summary>
    public string? RobotCode { get; }
    public int Slots { get; }
    public bool IsSuccess => Error is null;
    public static PlanCommandResult Success(Guid? planId) => new(planId, null);
    public static PlanCommandResult Failure(PlanCommandError error, Guid? planId = null) => new(planId, error);
    public static PlanCommandResult RobotFailure(PlanCommandError error, string robotCode, int slots = 0) => new(null, error, robotCode, slots);
}

public enum PlanCommandError
{
    InvalidRequest, FloorNotFound, FloorInactive, QueueConfigurationInvalid, NoCurrentPlan, TaskNotFound, TripNotFound, PriorityInvalid,
    NoPendingTasks, RobotNotInPlan, SlotFull, PickupMismatch, MapNotPublished, VersionConflict, PlanStale, NoAssignedTasks
}
