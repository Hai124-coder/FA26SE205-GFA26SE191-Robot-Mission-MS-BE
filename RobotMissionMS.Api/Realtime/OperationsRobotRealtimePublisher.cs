using RobotMissionMS.Api.Contracts;

namespace RobotMissionMS.Api.Realtime;

public interface IRobotStateRealtimePublisher
{
    /// <summary>Sends the same robot shape as GET /robots to the clients viewing the floor.</summary>
    Task PublishUpdatedAsync(string floor, FrontendRobot update, CancellationToken cancellationToken = default);
}

public sealed class OperationsRobotRealtimePublisher(IOperationsRealtimePublisher publisher) : IRobotStateRealtimePublisher
{
    public Task PublishUpdatedAsync(string floor, FrontendRobot update, CancellationToken cancellationToken = default) =>
        publisher.PublishAsync("robot.updated", floor, update, cancellationToken);
}
