namespace RobotMissionMS.Business.Features.Schedules.DTOs;

/// <summary>POST and PUT /schedules (docs/02 group 10). Recurrence is the list of weekdays 1 (Monday) to 7 (Sunday); empty means every day.
/// Without stops the route is the waste points or corridor points of the floor, like runSchedule of engine.js.</summary>
public sealed class ScheduleRequest
{
    public string? MissionType { get; init; }
    public string? Floor { get; init; }
    public string? Time { get; init; }
    public List<int>? Recurrence { get; init; }
    public List<string>? Stops { get; init; }
}

public sealed class ScheduleStatusRequest
{
    public bool? Active { get; init; }
    public bool? IsActive { get; init; }
}

public sealed class ScheduleResponse
{
    public required string Code { get; init; }
    public required string Name { get; init; }
    public required string MissionTypeCode { get; init; }
    public required string MissionTypeName { get; init; }
    public required bool MissionTypeActive { get; init; }
    public required string RobotTypeCode { get; init; }
    public required string RobotTypeName { get; init; }
    public required string Floor { get; init; }
    public required List<int> DaysOfWeek { get; init; }
    public required string RunTime { get; init; }
    public required List<string> Stops { get; init; }
    public required bool IsActive { get; init; }
    public DateTime? LastRunAt { get; init; }
    public string? LastResult { get; init; }
    public string? LastFailureReason { get; init; }
    public string? LastMissionStatus { get; init; }
    public DateTime? NextRunAt { get; init; }
}

public enum ScheduleError { TypeRequired, FloorRequired, TimeRequired, DaysInvalid, StopsInvalid, NotFound, FloorForbidden, RunInProgress, HasOpenRun }

/// <summary>What "Chạy thử ngay" did, for the sentence of runSchedule.</summary>
public enum ScheduleRunOutcome { Started, Waiting, TypeDisabled, NoStops, FloorMaintenance, NoRoute, MapNotPublished }

public sealed class ScheduleWriteResult
{
    public ScheduleResponse? Response { get; init; }
    public ScheduleError? Error { get; init; }
    public bool Changed { get; init; }
    public ScheduleRunOutcome? Outcome { get; init; }
    /// <summary>Robot that took the run (Started).</summary>
    public string? Robot { get; init; }
    public int MaxWaitMinutes { get; init; }
    public bool IsSuccess => Error is null;
    public static ScheduleWriteResult Failure(ScheduleError error) => new() { Error = error };
}
