using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.ChargingSessions.DTOs;

namespace RobotMissionMS.Business.Features.ChargingSessions.Services;

public interface IChargingSessionService
{
    Task<ChargingSessionListResult> ListAsync(ChargingSessionListQuery query, string? operatorFloor, CancellationToken cancellationToken = default);
    /// <summary>sendCharge: the CHARGE command (contracts/mqtt.md v0.9) sends a connected robot to its station now.</summary>
    Task<ChargingSessionCommandResult> QueueToHomeStationAsync(Guid robotId, Guid? actorUserId, DateTime now, CancellationToken cancellationToken = default, bool sendCharge = false);

    /// <summary>
    /// The robot reports CHARGING at its station on its own (Webots charges after every trip below 95 %): a session of the system opens and the
    /// robot is CHARGING, so it is not planned until it reports IDLE. False when the robot is not free or already has a session.
    /// </summary>
    Task<bool> StartBySelfAsync(Guid robotId, DateTime now, CancellationToken cancellationToken = default);
    Task<ChargingSessionCommandResult> QueueAsync(Guid robotId, Guid stationId, Guid? actorUserId, DateTime now, CancellationToken cancellationToken = default, bool sendCharge = false);
    Task<ChargingSessionCommandResult> StartAsync(Guid sessionId, DateTime now, CancellationToken cancellationToken = default);
    Task<ChargingSessionCommandResult> CompleteAsync(Guid sessionId, int batteryAtEnd, DateTime now, CancellationToken cancellationToken = default);
    Task<ChargingSessionCommandResult> InterruptAsync(Guid sessionId, int batteryAtEnd, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the open session of a robot along with the status the robot reports: CHARGING starts it, IDLE completes it, any other status
    /// interrupts it. A queued session with a CHARGE command waits for CHARGING: the robot is still on its way to the station.
    /// True when a session ended, so the robot may be free again.
    /// </summary>
    Task<bool> FollowRobotAsync(Guid robotId, string reportedStatus, int battery, DateTime now, CancellationToken cancellationToken = default);
}

public enum ChargingSessionReadError { InvalidQuery }
public sealed record ChargingSessionListResult(PagedResponse<ChargingSessionResponse>? Response, ChargingSessionReadError? Error)
{
    public bool IsSuccess => Error is null;
    public static ChargingSessionListResult Success(PagedResponse<ChargingSessionResponse> response) => new(response, null);
    public static ChargingSessionListResult Failure(ChargingSessionReadError error) => new(null, error);
}

public enum ChargingSessionCommandError { RobotNotFound, RobotHasNoHomeStation, StationNotFound, FloorMismatch, RobotNotAvailable, ActiveSessionExists, SessionNotFound, SessionNotQueued, SessionNotCharging, StationUnavailable, StationAtCapacity, InvalidBattery }
public sealed record ChargingSessionCommandResult(ChargingSessionResponse? Response, ChargingSessionCommandError? Error)
{
    public bool IsSuccess => Error is null;
    public static ChargingSessionCommandResult Success(ChargingSessionResponse response) => new(response, null);
    public static ChargingSessionCommandResult Failure(ChargingSessionCommandError error) => new(null, error);
}
