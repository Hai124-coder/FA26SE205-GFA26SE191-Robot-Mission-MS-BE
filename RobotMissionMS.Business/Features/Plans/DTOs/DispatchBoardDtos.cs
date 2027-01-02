namespace RobotMissionMS.Business.Features.Plans.DTOs;

/// <summary>The dispatch screen of one floor: who leaves next with what, and what waits. Source null: nothing could be chosen yet.</summary>
public sealed record DispatchBoardResponse(string Floor, DateTimeOffset? PausedAt, string? PausedBy, bool Maintenance, string? Source, int GatherSeconds, int EarlyMinutes, int LateMinutes,
    IReadOnlyList<DispatchRobotResponse> Robots, IReadOnlyList<DispatchNextResponse> Next, IReadOnlyList<DispatchMissionResponse> Waiting);

/// <summary>State: READY it may leave now, SOON it drives home or charges, BUSY it delivers, OFF it cannot work.</summary>
public sealed record DispatchRobotResponse(string Code, string Type, string State, DateTimeOffset? AvailableAt);

/// <summary>The next trip of a robot. Ready: it leaves at LeaveAt by itself, or when the Operator sends it while the floor is paused.</summary>
public sealed record DispatchNextResponse(string RobotCode, string RobotType, int Slots, decimal PayloadKg, decimal WeightKg, bool Ready, DateTimeOffset LeaveAt, DateTimeOffset BackAt,
    double DistanceM, string? PickupName, string? HomeName, IReadOnlyList<DispatchMissionResponse> Missions);

/// <summary>Reason, only for a waiting mission: NEW not looked at yet, HELD by the Operator, APPOINTMENT too early for it, CHOSEN waits for the robot the Operator chose,
/// BUSY no robot is free, NO_ROBOT none works, NO_PICKUP. RobotCode: the robot that takes it or probably will. Late: minutes after the appointment.</summary>
public sealed record DispatchMissionResponse(string MissionCode, string? DepartmentName, string Priority, string? ItemName, int? Quantity, string? Unit, decimal WeightKg, string? Note,
    DateTimeOffset CreatedAt, DateTimeOffset? DeadlineAt, string? DeadlineText, DateTimeOffset? Eta, int? Late, string? LateReason, string? RobotCode, string? ChosenRobot, string? Reason,
    bool Again, IReadOnlyList<string> Targets);
