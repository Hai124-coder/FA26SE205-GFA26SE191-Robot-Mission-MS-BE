using System.ComponentModel.DataAnnotations;
using RobotMissionMS.Business.Features.Tasks.Services;

namespace RobotMissionMS.Business.Features.Tasks.DTOs;

public sealed class TaskListQuery
{
    [Range(1, int.MaxValue)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
    [StringLength(200)] public string? Status { get; init; }
    [StringLength(50)] public string? Floor { get; init; }
    [StringLength(50)] public string? Type { get; init; }
    [StringLength(50)] public string? Department { get; init; }
    /// <summary>Robot code (MED-01).</summary>
    [StringLength(50)] public string? RobotId { get; init; }
    [StringLength(50)] public string? RequestCode { get; init; }
    public Guid? ImportId { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    [StringLength(100)] public string? Q { get; init; }
}

public sealed class TaskQueueQuery
{
    [StringLength(50)] public string? Floor { get; init; }
    [StringLength(50)] public string? Type { get; init; }
    [StringLength(50)] public string? Filter { get; init; }
}

/// <summary>One mission as shown in the queue, in a request and in its detail.</summary>
public sealed class TaskResponse
{
    public required string MissionCode { get; init; }
    public string? RequestCode { get; init; }
    public required int PartNo { get; init; }
    public required int PartCount { get; init; }
    public required string MissionType { get; init; }
    public required string MissionTypeName { get; init; }
    public string? ItemCode { get; init; }
    public string? ItemName { get; init; }
    public int? Quantity { get; init; }
    public string? Unit { get; init; }
    public int? MaxQtyPerSlot { get; init; }
    public decimal? WeightKg { get; init; }
    public string? Note { get; init; }
    public string? Department { get; init; }
    public string? DepartmentName { get; init; }
    public required string Floor { get; init; }
    public required string Priority { get; init; }
    public DateTime? DeadlineAt { get; init; }
    /// <summary>The deadline as people read it, with its day when that is not today.</summary>
    public string? DeadlineText { get; init; }
    public required bool IsLate { get; init; }
    public required long WaitedSeconds { get; init; }
    /// <summary>Null unless the mission waits for dispatch.</summary>
    public QueueScore? Score { get; init; }
    public required string Status { get; init; }
    public string? RobotCode { get; init; }
    public int? SlotNo { get; init; }
    public string? FailNote { get; init; }
    public required int FailCount { get; init; }
    public required bool IsOnboard { get; init; }
    public required IReadOnlyList<string> Actions { get; init; }
}

public sealed record TaskQueueResponse(IReadOnlyList<TaskResponse> Items, IReadOnlyList<TaskQueueType> Types);
public sealed record TaskQueueType(string Code, string Name);

/// <summary>SC-19: one day by default (Vietnam time); q is a mission, request or item code or an item name.</summary>
public sealed class TaskHistoryQuery
{
    [StringLength(100)] public string? Q { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
}

/// <summary>A row of pgMHist with what mInfoModal shows.</summary>
public sealed class TaskHistoryItem
{
    public required TaskResponse Task { get; init; }
    public required DateTime CreatedAt { get; init; }
    public DateTime? DoneAt { get; init; }
    public string? PickupName { get; init; }
    public string? CancelReason { get; init; }
    public string? LastFailNote { get; init; }
    public required bool EverFailed { get; init; }
    public required bool FromSchedule { get; init; }
}

/// <summary>mTimeline of engine.js. Event: CREATED, ASSIGNED, PICKED_UP, ARRIVED, DELIVERY_FAILED, RETURNED, RESCHEDULED,
/// COMPLETED_BY_SENSOR, COMPLETED, COMPLETED_BY_HUMAN, CANCELLED.</summary>
public sealed record TaskTimelineEvent(DateTime At, string Event, string? Robot = null, int? Slot = null, string? Detail = null,
    string? FileName = null, string? ScheduleCode = null);
