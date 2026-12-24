namespace RobotMissionMS.Business.Features.Incidents.Services;

/// <summary>
/// A robot goes on with its order while it has no connection (contracts/mqtt.md 1c). When the Operator handled it as broken meanwhile, its trip is
/// closed and the missions may wait in the queue or run on another robot: what the robot did is put right as soon as it reports again.
/// </summary>
public interface IClosedTripService
{
    /// <summary>The sensor saw these missions delivered (STOP_DONE kept by the robot while it was offline).</summary>
    Task DeliveredAsync(Guid robotId, string tripCode, IReadOnlyList<string> missionCodes, DateTime at, CancellationToken cancellationToken = default);

    /// <summary>
    /// The robot is connected again: still on this order, or without one when it already took the CANCEL that waited for it. loaded: the missions
    /// whose cargo its sensors see, with their compartment.
    /// </summary>
    Task RobotBackAsync(Guid robotId, string? tripCode, IReadOnlyDictionary<string, int> loaded, CancellationToken cancellationToken = default);
}
