using System.ComponentModel.DataAnnotations;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Plans.DTOs;

public sealed class PlanCurrentQuery { [StringLength(50)] public string? Floor { get; init; } }
public sealed class PlanListQuery
{
    [Range(1, int.MaxValue)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
    [StringLength(50)] public string? Floor { get; init; }
    [StringLength(100)] public string? Status { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
}

public sealed class TripListQuery
{
    [Range(1, int.MaxValue)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
    [StringLength(100)] public string? Status { get; init; }
    /// <summary>Trip kind of the frontend: DELIVERY, REASSIGN, WASTE, CLEAN (comma separated).</summary>
    [StringLength(100)] public string? Kind { get; init; }
    /// <summary>Robot code (MED-01) or id.</summary>
    [StringLength(50)] public string? RobotId { get; init; }
    [StringLength(50)] public string? Floor { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
}

public class PlanSummaryResponse
{
    public required Guid Id { get; init; }
    public required string PlanCode { get; init; }
    public string? ReleasedBy { get; init; }
    public decimal? LateMinutes { get; init; }
    public decimal? BaselineLateMinutes { get; init; }
    public int BaselineLateTaskCount { get; init; }
    /// <summary>When the last robot is back at its station.</summary>
    public DateTimeOffset? FinishAt { get; init; }
    /// <summary>The same for the missions of this plan sent one after the other in the order they came in.</summary>
    public DateTimeOffset? BaselineFinishAt { get; init; }
    /// <summary>Released plans: "Đang chạy" while a trip runs, then "2/3 hoàn thành · 1 người giao tay · 1 không thành công" (batch result of engine.js).</summary>
    public string? Result { get; init; }
    public required string Floor { get; init; }
    public required string Status { get; init; }
    public required string Source { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ReleasedAt { get; init; }
    public int ManualEditCount { get; init; }
    public long Version { get; init; }
    public int TripCount { get; init; }
    public int AssignedTaskCount { get; init; }
    public int WaitingTaskCount { get; init; }
    public int EstimatedLateTaskCount { get; init; }
    public decimal? EstimatedDistanceM { get; init; }
    public decimal? BaselineDistanceM { get; init; }
    public int? EstimatedDurationSec { get; init; }
    public int? BaselineDurationSec { get; init; }
}

public sealed class PlanDetailResponse : PlanSummaryResponse
{
    public int StopSeconds { get; init; }
    /// <summary>A delivery counts as late from this many seconds after its deadline.</summary>
    public int GraceSeconds { get; init; }
    public IReadOnlyList<PlanTripResponse> Trips { get; init; } = [];
    public IReadOnlyList<PlanTaskResponse> Tasks { get; init; } = [];
    /// <summary>Robots that are not free now but could take waiting missions of their type later.</summary>
    public IReadOnlyList<PlanBusyRobotResponse> Busy { get; init; } = [];
}

public sealed class PlanBusyRobotResponse
{
    public required string RobotCode { get; init; }
    public required string RobotType { get; init; }
    public DateTimeOffset? AvailableAt { get; init; }
}

public sealed class PlanTripResponse
{
    public required Guid Id { get; init; }
    public required int Sequence { get; init; }
    public required Guid RobotId { get; init; }
    public required string RobotCode { get; init; }
    public required string RobotType { get; init; }
    public int Battery { get; init; }
    public int Slots { get; init; }
    public decimal WeightKg { get; init; }
    public decimal? PayloadKg { get; init; }
    public string? HomeName { get; init; }
    public string? PickupName { get; init; }
    /// <summary>Robots of the draft with the same type: a mission of this trip may be moved to them.</summary>
    public IReadOnlyList<string> MoveTargets { get; init; } = [];
    public string? PickupLocation { get; init; }
    public DateTimeOffset? EstimatedStartAt { get; init; }
    public DateTimeOffset? EstimatedEndAt { get; init; }
    public decimal? EstimatedDistanceM { get; init; }
    public IReadOnlyList<PlanStopResponse> Stops { get; init; } = [];
}

public sealed class PlanStopResponse
{
    public required Guid Id { get; init; }
    public required int Sequence { get; init; }
    public required string Location { get; init; }
    public required string Action { get; init; }
    public DateTimeOffset? EstimatedArrivedAt { get; init; }
    public DateTimeOffset? EstimatedDepartedAt { get; init; }
    public decimal? CumulativeDistanceM { get; init; }
}

public sealed class PlanTaskResponse
{
    public required Guid Id { get; init; }
    public required Guid MissionId { get; init; }
    public required string MissionCode { get; init; }
    public required string Status { get; init; }
    public required string Priority { get; init; }
    public string? DepartmentName { get; init; }
    public DateTimeOffset? DeadlineAt { get; init; }
    /// <summary>The deadline as people read it, with its day when that is not today.</summary>
    public string? DeadlineText { get; init; }
    public string? RobotCode { get; init; }
    public int? SlotNo { get; init; }
    public int? DeliveryStopSequence { get; init; }
    public DateTimeOffset? EstimatedDeliveryAt { get; init; }
    public string? WaitReason { get; init; }
    public string? LateReason { get; init; }
    public int? LateMinutes { get; init; }
    public string? Note { get; init; }
    public string? ItemName { get; init; }
    public int? Quantity { get; init; }
    public string? Unit { get; init; }
    public decimal WeightKg { get; init; }
    /// <summary>Null without a deadline. Late: minutes after the deadline; on time: minutes to spare.</summary>
    public PlanDueResponse? Due { get; init; }
    /// <summary>Robots of the draft a waiting mission may be given to.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];
}

public sealed record PlanDueResponse(bool Late, int Minutes);

public class TripListItemResponse
{
    public required Guid Id { get; init; }
    public required string TripCode { get; init; }
    public required string Status { get; init; }
    public required string Floor { get; init; }
    public required Guid RobotId { get; init; }
    public required string RobotCode { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DispatchedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public int TaskCount { get; init; }
    public TripDispatchStatusResponse? Dispatch { get; init; }
}

public sealed class TripDispatchStatusResponse
{
    public required string Status { get; init; }
    public int AttemptCount { get; init; }
    public DateTimeOffset NextAttemptAt { get; init; }
    public DateTimeOffset? SentAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed class TripDetailResponse : TripListItemResponse
{
    public TripCurrentStopResponse? CurrentStop { get; init; }
    public IReadOnlyList<TripStopResponse> Stops { get; init; } = [];
    public IReadOnlyList<TripTaskResponse> Tasks { get; init; } = [];
}

public sealed class TripCurrentStopResponse
{
    public required int Sequence { get; init; }
    public required string Location { get; init; }
    public required string Action { get; init; }
    public required string Status { get; init; }
}

public sealed class TripStopResponse
{
    public required Guid Id { get; init; }
    public required int Sequence { get; init; }
    public required string Location { get; init; }
    public required string Action { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset? ArrivedAt { get; init; }
    public DateTimeOffset? DepartedAt { get; init; }
}

public sealed class TripTaskResponse
{
    public required Guid MissionId { get; init; }
    public required string MissionCode { get; init; }
    public required string Status { get; init; }
    public required string MissionType { get; init; }
    public int? SlotNo { get; init; }
    public string? CompartmentStatus { get; init; }
    public string? Department { get; init; }
    public DateTimeOffset? PickedUpAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>The trips screen: running trips with their stops and compartments, and the last finished trips.</summary>
public sealed class TripBoardResponse
{
    public IReadOnlyList<TripBoardItemResponse> Active { get; init; } = [];
    public IReadOnlyList<TripBoardFinishedResponse> Finished { get; init; } = [];
}

public sealed class TripBoardItemResponse
{
    public required Guid Id { get; init; }
    public required string TripCode { get; init; }
    public required string Kind { get; init; }
    public required string RobotCode { get; init; }
    public required string Status { get; init; }
    public int Slots { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public bool PickedUp { get; init; }
    public decimal OnboardKg { get; init; }
    public IReadOnlyList<TripBoardStopResponse> Stops { get; init; } = [];
    public IReadOnlyList<TripBoardMissionResponse> Missions { get; init; } = [];
}

public sealed class TripBoardStopResponse
{
    public required int Sequence { get; init; }
    public required string Action { get; init; }
    public required string LocationName { get; init; }
    public bool Done { get; init; }
    public DateTimeOffset? DoneAt { get; init; }
    /// <summary>Planned arrival from the released plan.</summary>
    public DateTimeOffset? EstimatedAt { get; init; }
    public DateTimeOffset? WaitDeadlineAt { get; init; }
    public IReadOnlyList<string> MissionCodes { get; init; } = [];
}

public sealed class TripBoardMissionResponse
{
    public required string MissionCode { get; init; }
    public required string Status { get; init; }
    public int? SlotNo { get; init; }
    public string? ItemName { get; init; }
    public int? Quantity { get; init; }
    public string? Unit { get; init; }
    public bool Onboard { get; init; }
}

public sealed class TripBoardFinishedResponse
{
    public required string TripCode { get; init; }
    public required string RobotCode { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public int StopCount { get; init; }
}

public sealed record PlanBatchDetail(PlanSummaryResponse Plan, IReadOnlyList<PlanBatchTask> Tasks);
public sealed record PlanBatchTask(string MissionCode, string? DestinationName, MissionPriority Priority, string? RobotCode, MissionStatus Status, bool Onboard,
    string? FailNote);
