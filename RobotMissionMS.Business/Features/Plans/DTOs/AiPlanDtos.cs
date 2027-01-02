namespace RobotMissionMS.Business.Features.Plans.DTOs;

// POST /plan of the AI scheduler (contracts/ai-api.md in the Simulator-AI repository). Codes are the public ones (MED-01, NV-…).
public sealed record AiPlanRequest(DateTime Now, AiPlanConfig Config, IReadOnlyList<AiPlanRobot> Robots, IReadOnlyList<AiPlanRobot> BusyRobots,
    IReadOnlyList<AiPlanTask> Tasks, IReadOnlyDictionary<string, Dictionary<string, double>> Distances);

public sealed record AiPlanConfig(IReadOnlyDictionary<string, double> PriorityWeight, double GraceSeconds, double Beta, double ServiceSeconds, double MinBattery)
{
    public bool OnePickupPerTrip { get; init; } = true;
    public bool PickupOneAtATime { get; init; }
    public double SpeedFactor { get; init; } = 1;
    /// <summary>% per metre, and the % that must be left when the robot is home again (BR-12).</summary>
    public double BatteryPerMeter { get; init; }
    public double ReserveBattery { get; init; }
}

/// <summary>Node: the home of the robot. AvailableAt: when it can leave, null when it can leave now.</summary>
public sealed record AiPlanRobot(string RobotId, string Type, string Node, double Speed, int Slots, int Battery, DateTime? AvailableAt = null);

/// <summary>Deadline: the appointment of the mission, or its due time by age and priority when it has none (PlannerSettings.Due). Earliest: an appointment is
/// not met before this. RobotId: the robot the Operator chose.</summary>
public sealed record AiPlanTask(string TaskId, string Priority, string RobotType, string Pickup, string Dropoff, int Slots, DateTime? Deadline, DateTime? Earliest = null,
    string? RobotId = null);

public sealed record AiPlanReply(IReadOnlyList<AiPlanTrip>? Plans, AiPlanMeta? Meta);

public sealed record AiPlanTrip(string RobotId, IReadOnlyList<AiPlanStop> Stops);

public sealed record AiPlanStop(int Seq, string NodeId, string Action, IReadOnlyList<string> TaskIds);

public sealed record AiPlanMeta(string? Algorithm, double ElapsedMs);
