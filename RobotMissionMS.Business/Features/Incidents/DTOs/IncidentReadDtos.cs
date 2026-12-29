using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Incidents.DTOs;

/// <summary>GET /incidents of the mock: one tab of the list plus the counts of every tab and the statistics.</summary>
public sealed class IncidentListResponse
{
    public required string Filter { get; init; }
    public required IReadOnlyList<IncidentFilterCount> Filters { get; init; }
    public required IReadOnlyList<IncidentSummaryResponse> Items { get; init; }
    public string? DefaultId { get; init; }
    public required IncidentStatsResponse Stats { get; init; }
}

public sealed record IncidentFilterCount(string Key, int Count);

public class IncidentSummaryResponse
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public required AlertCategory Category { get; init; }
    public string? RobotCode { get; init; }
    public required bool Open { get; init; }
    public required DateTime DetectedAt { get; init; }
    public required AlertSeverity Severity { get; init; }
    public required IncidentPhase Phase { get; init; }
    public required IncidentCargoState Cargo { get; init; }
    public bool AsFault { get; init; }
    public bool SelfFailed { get; init; }
    public bool RobotConnected { get; init; }
}

public sealed class IncidentDetailResponse : IncidentSummaryResponse
{
    public bool RobotExists { get; init; }
    public DateTime? ResolvedAt { get; init; }
    public string? Resolution { get; init; }
    public string? ResolvedBy { get; init; }
    public IncidentAction? Proposal { get; init; }
    public string? ProposalTarget { get; init; }
    public int? ProposalTargetBattery { get; init; }
    public bool HasSpare { get; init; }
    public IReadOnlyList<IncidentAction> Options { get; init; } = [];
    public IReadOnlyList<IncidentMissionResponse> Remaining { get; init; } = [];
    public IReadOnlyList<string> StopsLeft { get; init; } = [];
    public IReadOnlyList<IncidentTimelineResponse> Timeline { get; init; } = [];
    /// <summary>Department where the robot stands (A1) or where the wrong compartment was emptied (A4).</summary>
    public string? StopLocationCode { get; init; }
    public string? StopLocationName { get; init; }
    public string? PickupName { get; init; }
    public string? HumanName { get; init; }
    public DateTime? HumanSince { get; init; }
    public int SelfTries { get; init; }
    public DateTime? SelfNextTryAt { get; init; }
    public IReadOnlyList<IncidentOperatorResponse> Operators { get; init; } = [];
    public int HeartbeatTimeoutSeconds { get; init; }
    /// <summary>Messages of the robot got lost and nobody has said yet where its cargo is.</summary>
    public bool CargoUnsure { get; init; }
    /// <summary>Has to be answered with AS_FAULT; null when the sensors of the robot told where the cargo is.</summary>
    public IncidentCargoCheck? CargoCheck { get; init; }
    /// <summary>While it is open: the last stored position of the robot and the rooms of its floor, in metres, to say where somebody has to go.</summary>
    public double? RobotX { get; init; }
    public double? RobotY { get; init; }
    public IReadOnlyList<IncidentRoom> Rooms { get; init; } = [];
    /// <summary>Cargo is where it was when the incident was raised; the robot may have handed over its last delivery since.</summary>
    public IncidentCargoState CargoNow => Open && Cargo is IncidentCargoState.Onboard or IncidentCargoState.Pickup && Remaining.Count == 0 ? IncidentCargoState.None : Cargo;
}

/// <summary>A room on the map: its bottom left corner and its size in metres.</summary>
public sealed record IncidentRoom(string Name, double X, double Y, double W, double H)
{
    /// <summary>0 inside the room.</summary>
    public double DistanceTo(double x, double y) => double.Hypot(Math.Max(0, Math.Max(X - x, x - X - W)), Math.Max(0, Math.Max(Y - y, y - Y - H)));
}

/// <summary>CanBeAtPickup: the pickup is not reported as done, so the robot may not have loaded yet.</summary>
public sealed record IncidentCargoCheck(string? PickupName, bool CanBeAtPickup, IReadOnlyList<IncidentMissionResponse> Missions);

public sealed record IncidentMissionResponse(string Code, string? DepartmentName, MissionPriority Priority, int? Slot, string? ItemName, int? Quantity, string? Unit);
public sealed record IncidentTimelineResponse(DateTime At, string Text, string? Who);
public sealed record IncidentOperatorResponse(string Name, int BusyWith, bool IsMe);

/// <summary>KPIs of today (hospital time) for the Supervisor. Only Open and OldestOpenSeconds also count incidents of earlier days.</summary>
public sealed class IncidentStatsResponse
{
    public int Open { get; init; }
    public int? OldestOpenSeconds { get; init; }
    public int Resolved { get; init; }
    public int ByOperator { get; init; }
    public int Auto { get; init; }
    public double? AvgOperatorSeconds { get; init; }
    public int DeliveredByHuman { get; init; }
    public int Total { get; init; }
}

/// <summary>Someone sent by an Operator, drawn on the live map next to the robot (humanMarkers of the mock).</summary>
public sealed record IncidentHumanMarker(string IncidentId, string Floor, string RobotCode, string Name, string? PickupCode);
