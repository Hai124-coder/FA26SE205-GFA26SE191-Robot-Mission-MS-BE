using System.ComponentModel.DataAnnotations;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Plans.DTOs;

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

/// <summary>One choice that left: a robot with the missions it took. ReleasedBy null: the system sent it.</summary>
public sealed class PlanSummaryResponse
{
    public required Guid Id { get; init; }
    public required string PlanCode { get; init; }
    public required string Floor { get; init; }
    public required string Status { get; init; }
    public required string Source { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ReleasedAt { get; init; }
    public string? ReleasedBy { get; init; }
    /// <summary>Missions whose robot the Operator chose.</summary>
    public int ManualEditCount { get; init; }
    public int TripCount { get; init; }
    public IReadOnlyList<string> RobotCodes { get; init; } = [];
    public int AssignedTaskCount { get; init; }
    public decimal? EstimatedDistanceM { get; init; }
    /// <summary>Weighted late minutes of the queue at that moment, as planned, and with first come, first served.</summary>
    public decimal? LateMinutes { get; init; }
    public decimal? BaselineLateMinutes { get; init; }
    /// <summary>Average seconds until the queue of that moment is delivered, as planned, and with first come, first served. Null: stored before script 031.</summary>
    public int? AverageDeliverySec { get; init; }
    public int? BaselineAverageDeliverySec { get; init; }
    /// <summary>"Đang chạy" while a trip runs, then "2/3 hoàn thành · 1 người giao tay · 1 không thành công" (batch result of engine.js).</summary>
    public string? Result { get; init; }
}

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
