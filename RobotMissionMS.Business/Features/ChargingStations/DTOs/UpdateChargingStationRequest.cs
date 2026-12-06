namespace RobotMissionMS.Business.Features.ChargingStations.DTOs;

public sealed class UpdateChargingStationRequest
{
    /// <summary>1 to 8, checked by the service so the error comes in Vietnamese.</summary>
    public int Capacity { get; init; }
}
