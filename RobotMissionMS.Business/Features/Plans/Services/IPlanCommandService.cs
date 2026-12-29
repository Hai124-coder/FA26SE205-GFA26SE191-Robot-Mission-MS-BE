namespace RobotMissionMS.Business.Features.Plans.Services;

using RobotMissionMS.Business.Features.Plans.DTOs;

public interface IPlanCommandService
{
    /// <summary>
    /// Replaces the draft of the floor with a new one: the AI scheduler plans it, or the fallback algorithm (BR-15) when the AI is
    /// off, down, too slow or breaks a rule. userId null: made by the system.
    /// </summary>
    Task<PlanCommandResult> CreateDraftAsync(Guid? userId, string floor, CancellationToken cancellationToken = default, string? reason = null);

    /// <summary>Plans again when the floor has a draft, or drops the draft when nothing waits. With a mission: only when the draft contains it.
    /// userId null: made by the system.</summary>
    Task RefreshDraftAsync(Guid? userId, string floor, string reason, Guid? missionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Missions came into the queue while a draft waits for the Operator: the draft is made again with them, so that an urgent one is not left behind
    /// at the release. Without a draft nothing is planned. A draft with manual edits is kept (BR-14); the screen names the missions it lacks.
    /// True: the draft was made again.
    /// </summary>
    Task<bool> IncludeNewMissionsAsync(string floor, string reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// A robot became free (autoDraft of engine.js): drafts a plan when missions of its type wait on its floor. A draft with manual
    /// edits is kept (BR-14) and only an event tells the Operator.
    /// </summary>
    Task AutoDraftAsync(Guid robotId, CancellationToken cancellationToken = default);
    Task<PlanCommandResult> ReassignTaskAsync(Guid userId, string floor, Guid taskId, Guid? robotId, PlanVersion version, CancellationToken cancellationToken = default);
    Task<PlanCommandResult> ChangeTaskPriorityAsync(Guid userId, string floor, Guid taskId, string priority, PlanVersion version, CancellationToken cancellationToken = default);
    Task<PlanCommandResult> RemoveTripAsync(Guid userId, string floor, Guid robotId, PlanVersion version, CancellationToken cancellationToken = default);

    /// <summary>Succeeds with a null plan when the floor has no draft.</summary>
    Task<PlanCommandResult> DiscardCurrentAsync(Guid? userId, string floor, PlanVersion? version, CancellationToken cancellationToken = default);

    /// <summary>PlanStale: a robot is no longer ready; the draft was made again and PlanId is the new draft (or null when none).</summary>
    Task<PlanCommandResult> ReleaseCurrentAsync(Guid userId, string floor, PlanVersion version, CancellationToken cancellationToken = default);
}

public sealed class PlanCommandResult
{
    private PlanCommandResult(Guid? planId, PlanCommandError? error, string? robotCode = null, int slots = 0, int battery = 0, int batteryNeeded = 0)
    {
        PlanId = planId; Error = error; RobotCode = robotCode; Slots = slots; Battery = battery; BatteryNeeded = batteryNeeded;
    }
    public Guid? PlanId { get; }
    public PlanCommandError? Error { get; }
    /// <summary>The robot an error is about.</summary>
    public string? RobotCode { get; }
    public int Slots { get; }
    public int Battery { get; }
    public int BatteryNeeded { get; }
    public bool IsSuccess => Error is null;
    public static PlanCommandResult Success(Guid? planId) => new(planId, null);
    public static PlanCommandResult Failure(PlanCommandError error, Guid? planId = null) => new(planId, error);
    public static PlanCommandResult RobotFailure(PlanCommandError error, string robotCode, int slots = 0) => new(null, error, robotCode, slots);
    public static PlanCommandResult BatteryFailure(string robotCode, int battery, int needed) => new(null, PlanCommandError.BatteryShort, robotCode, battery: battery, batteryNeeded: needed);
}

public enum PlanCommandError
{
    InvalidRequest, FloorNotFound, FloorInactive, QueueConfigurationInvalid, NoCurrentPlan, TaskNotFound, TripNotFound, PriorityInvalid,
    NoPendingTasks, RobotNotInPlan, SlotFull, PickupMismatch, BatteryShort, MapNotPublished, VersionConflict, PlanStale, NoAssignedTasks,
    FloorMaintenance, NoRoute, PlanningPaused
}
