using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.Robots.DTOs;

/// <summary>Body of POST /robots and PUT /robots/{code} (robotModal of engine.js). Id is ignored on PUT; type and floor change only while the robot is new.</summary>
public sealed class SaveRobotRequest
{
    [StringLength(40)] public string? Id { get; init; }
    [StringLength(50)] public string? Type { get; init; }
    [StringLength(50)] public string? Floor { get; init; }
    [StringLength(50)] public string? Home { get; init; }
    [StringLength(200)] public string? Note { get; init; }
}

/// <summary>Body of PUT /robot-types/{type} (rtypeModal of engine.js). Slots and slotKg are ignored for a type without slots.</summary>
public sealed class SaveRobotTypeRequest
{
    [StringLength(100)] public string? Name { get; init; }
    public decimal? Slots { get; init; }
    public decimal? Speed { get; init; }
    public decimal? SlotKg { get; init; }
    public decimal? Payload { get; init; }
    [StringLength(100)] public string? HomeLabel { get; init; }
    [StringLength(200)] public string? Description { get; init; }
}

public sealed record RobotRef(Guid Id, string Code, string Floor);

public sealed record RobotSaved(RobotRef Robot, bool Changed);

public sealed record RobotSuspended(RobotRef Robot, bool Pending);

public sealed record RobotTypeSaved(RobotTypeResponse Type, bool Changed);

/// <summary>S.retired of engine.js: a decommissioned robot, its history is kept.</summary>
public sealed record RetiredRobotResponse(string Code, string Type, string Floor, DateTime RetiredAt, string? By);

/// <summary>What SC-14 shows besides the live state: the type, recent activity and today's performance.</summary>
public sealed class RobotOverviewResponse
{
    public required string Code { get; init; }
    public required string Type { get; init; }
    public required string TypeName { get; init; }
    public int TypeSlots { get; init; }
    public decimal? SlotKg { get; init; }
    public string? SlotDim { get; init; }
    public decimal? Speed { get; init; }
    public string? Note { get; init; }
    public string? HomeCode { get; init; }
    public string? HomeName { get; init; }
    public RobotStationResponse? ChargingAt { get; init; }
    public IReadOnlyList<RobotEventResponse> Events { get; init; } = [];
    public RobotTodayResponse? Today { get; init; }
    public IReadOnlyList<string> Blockers { get; init; } = [];
}

public sealed record RobotStationResponse(string Code, string Name, int Used, int Ports);

public sealed record RobotEventResponse(DateTime At, string Action, string? Text, string Target);

/// <summary>robotStats() of engine.js for the current Vietnam day. Availability is not measured yet, so the score leaves it out.</summary>
public sealed record RobotTodayResponse(int? Score, int Done, int ByHuman, int Failed, double? OnTime, int DeadlineCount, int LateCount, int Incidents, int IncidentsOpen);
