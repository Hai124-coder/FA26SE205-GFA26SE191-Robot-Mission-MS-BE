using RobotMissionMS.Business.Features.ChargingStations.DTOs;

namespace RobotMissionMS.Business.Features.ChargingStations.Services;

public enum UpdateChargingStationError { InvalidRequest, NotFound, AmbiguousCode, CapacityBelowActiveSessions }

public sealed class UpdateChargingStationResult
{
    private UpdateChargingStationResult(ChargingStationResponse? response, UpdateChargingStationError? error, int busy)
    { Response = response; Error = error; Busy = busy; }
    public ChargingStationResponse? Response { get; }
    public UpdateChargingStationError? Error { get; }

    /// <summary>CapacityBelowActiveSessions: robots charging at the station now.</summary>
    public int Busy { get; }
    public bool IsSuccess => Error is null;
    public static UpdateChargingStationResult Success(ChargingStationResponse response) => new(response, null, 0);
    public static UpdateChargingStationResult Failure(UpdateChargingStationError error, int busy = 0) => new(null, error, busy);
}
