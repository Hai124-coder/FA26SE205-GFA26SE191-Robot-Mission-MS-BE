namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>
/// Continuous dispatch of a floor (BR-14, BR-52). Orders wait in one queue. When a robot has delivered everything, its next trip is chosen while it
/// drives home, and it leaves by itself when it is ready; until then an urgent order can still take a place. The Operator steps in when needed:
/// pause the floor, send a robot, hold a mission back or give it to a robot.
/// </summary>
public interface IDispatchService
{
    /// <summary>Chooses the next trips of the floor and lets the robots leave that are ready, unless the floor is paused.</summary>
    Task<DispatchPreview> RunAsync(string floor, CancellationToken cancellationToken = default);

    Task<DispatchError?> SetPausedAsync(Guid userId, string floor, bool paused, CancellationToken cancellationToken = default);

    /// <summary>The Operator sends a robot now with the missions they see on the screen.</summary>
    Task<DispatchError?> SendAsync(Guid userId, string floor, Guid robotId, IReadOnlyCollection<Guid> missionIds, CancellationToken cancellationToken = default);

    /// <summary>The Operator gives a waiting mission to a robot, holds it back, or leaves the choice to the system (robotId null, hold false).</summary>
    Task<DispatchError?> ArrangeAsync(Guid userId, string floor, Guid missionId, Guid? robotId, bool hold, CancellationToken cancellationToken = default);
}

public enum DispatchError
{
    FloorNotFound, TaskNotFound, NotWaiting, RobotNotOfFloor, RobotTypeMismatch, RobotNotWorking, RobotFull, RobotNotReady, TripChanged, Paused, FloorMaintenance, NoRoute
}
