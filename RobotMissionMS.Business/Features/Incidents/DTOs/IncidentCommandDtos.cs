using System.ComponentModel.DataAnnotations;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Incidents.DTOs;

/// <summary>Body of POST /incidents/{id}/actions (docs/02 section 9).</summary>
public sealed class ApplyIncidentActionRequest
{
    [StringLength(30)] public string? Action { get; init; }
    /// <summary>Name of the Operator sent for HUMAN.</summary>
    [StringLength(200)] public string? Assignee { get; init; }
    /// <summary>HUMAN_DONE: MAINTENANCE or CHARGE.</summary>
    [StringLength(30)] public string? After { get; init; }
    /// <summary>REASSIGN: code of the replacement robot. targetRobotId is the name in docs/02.</summary>
    [StringLength(50)] public string? RobotId { get; init; }
    [StringLength(50)] public string? TargetRobotId { get; init; }
    /// <summary>FAIL and GO_ON.</summary>
    [StringLength(500)] public string? Reason { get; init; }
    [StringLength(2000)] public string? Note { get; init; }
    /// <summary>AS_FAULT when decision.cargoCheck is given: where the Operator saw the cargo, PICKUP or ONBOARD.</summary>
    [StringLength(20)] public string? Cargo { get; init; }
    /// <summary>AS_FAULT with ONBOARD: missions the departments already took from the robot.</summary>
    [MaxLength(50)] public IReadOnlyList<string>? Received { get; init; }
}

/// <summary>
/// raiseIncident() and raiseAlert() of engine.js, raised by robot events and the connection monitor, or by /dev/scenarios.
/// </summary>
public sealed record RaiseIncidentRequest
{
    public required string Type { get; init; }
    public Guid? RobotId { get; init; }
    /// <summary>raiseAlert: the robot keeps going and the cargo, missions and proposal are given. Otherwise they come from the trip.</summary>
    public bool Alert { get; init; }
    public IncidentAction? Proposal { get; init; }
    public IncidentCargoState? Cargo { get; init; }
    public IReadOnlyList<Guid>? MissionIds { get; init; }
    public string? Why { get; init; }
    public string? StopLocationCode { get; init; }
    public bool AsFault { get; init; }
    /// <summary>The robot clears the way itself (B3, B7): true succeeds at the second try, false gives up after three unless the robot reports it cleared.</summary>
    public bool? SelfFixSucceeds { get; init; }
    /// <summary>The robot stands still with an error (FAULT, NO_ROUTE): ERROR in the database and STOP to the robot.</summary>
    public bool StopRobot { get; init; }
    /// <summary>The robot stopped by itself (battery under 10 %): ERROR in the database only.</summary>
    public bool RobotError { get; init; }
    /// <summary>S.sim.noSpare of engine.js: the proposal is made as if no robot of the same type were free.</summary>
    public bool IgnoreSpare { get; init; }
    /// <summary>Raised by the system from what the robot reported: nothing is raised while the robot has an open incident of the same type.</summary>
    public bool SkipIfOpen { get; init; }
    /// <summary>Messages of the robot got lost (STALLED), so the database may be wrong about the cargo: the Operator says where it is before anything is handed over.</summary>
    public bool CargoUnsure { get; init; }
    /// <summary>A trip closed without the robot, whose cargo is still on it: the missions leave the queue and go back to that trip.</summary>
    public Guid? ClosedTripId { get; init; }
    /// <summary>With ClosedTripId: the compartment of each mission.</summary>
    public IReadOnlyDictionary<Guid, int>? Slots { get; init; }
    /// <summary>The robot already stands still on its own (OBSTACLE reported by Webots): no STOP is sent.</summary>
    public bool RobotStopped { get; init; }
    public IReadOnlyList<string>? Notes { get; init; }
    public string? ScenarioCode { get; init; }
    /// <summary>Floor of an incident without a robot (SCHEDULE_LATE of a schedule).</summary>
    public Guid? ZoneId { get; init; }
    public Guid? ActorUserId { get; init; }
}

public sealed record IncidentMessage(string Message, string Kind);
