using RobotMissionMS.Business.Features.Incidents.DTOs;

namespace RobotMissionMS.Business.Features.Incidents.Services;

public interface IIncidentCommandService
{
    Task<IncidentCommandResult> RaiseAsync(RaiseIncidentRequest request, CancellationToken cancellationToken = default);

    /// <summary>One button of the Operator. floor: the floor of the Operator.</summary>
    Task<IncidentCommandResult> ApplyActionAsync(string code, Guid actorUserId, string floor, ApplyIncidentActionRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// simConn of engine.js: the robot reports again, so its open DISCONNECTED incident closes. An incident handled as a broken robot stays with
    /// the Operator; its cargo is taken again from what the robot did meanwhile.
    /// </summary>
    Task RobotReconnectedAsync(Guid robotId, CancellationToken cancellationToken = default);

    /// <summary>The AI answered again, so the open AI_DOWN incident closes by the system (closeInc of engine.js).</summary>
    Task AiRecoveredAsync(CancellationToken cancellationToken = default);

    /// <summary>selfTick of engine.js: one try every 8 seconds for the incidents the robot is clearing itself.</summary>
    Task AdvanceSelfFixAsync(CancellationToken cancellationToken = default);

    /// <summary>closeInc(…, true) of engine.js when the robot reports the cause is gone (department took the cargo, grace ran out). Returns the codes closed.</summary>
    Task<IReadOnlyList<string>> CloseBySystemAsync(Guid robotId, string type, string resolution, string? timeline = null, CancellationToken cancellationToken = default);

    /// <summary>The robot left the pickup on its own (PICKUP_FAILED): the open A5 closes and the missions not loaded go back to the queue (goPartial).</summary>
    Task<IReadOnlyList<string>> PickupAbandonedAsync(Guid robotId, CancellationToken cancellationToken = default);

    /// <summary>The robot reported it cleared the way (OBSTACLE): its next own try succeeds. With no try left the incident ends, unless a person was sent.</summary>
    Task RobotClearedAsync(Guid robotId, string error, CancellationToken cancellationToken = default);
}

public enum IncidentCommandError
{
    InvalidRequest, NotFound, FloorForbidden, Closed, NotHumanPhase, NotDecidePhase, ActionNotAllowed, AssigneeRequired, AssigneeOtherFloor, NoSpareRobot, RobotNotFound,
    CargoRequired, RobotOffline
}

public sealed class IncidentCommandResult
{
    private IncidentCommandResult(string? code, IReadOnlyList<IncidentMessage> messages, IncidentCommandError? error) { Code = code; Messages = messages; Error = error; }
    /// <summary>SC-… of the incident; null when nothing was raised.</summary>
    public string? Code { get; }
    /// <summary>Notices made while the action ran (toast() of engine.js).</summary>
    public IReadOnlyList<IncidentMessage> Messages { get; }
    public IncidentCommandError? Error { get; }
    public bool IsSuccess => Error is null;
    public static IncidentCommandResult Success(string? code, IReadOnlyList<IncidentMessage> messages) => new(code, messages, null);
    public static IncidentCommandResult Failure(IncidentCommandError error) => new(null, [], error);
}
