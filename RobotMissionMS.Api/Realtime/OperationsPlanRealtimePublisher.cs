using RobotMissionMS.Business.Features.Plans.Services;

namespace RobotMissionMS.Api.Realtime;

public sealed class OperationsPlanRealtimePublisher(IOperationsRealtimePublisher publisher) : IPlanRealtimePublisher
{
    public Task PublishDraftedAsync(string floor, CancellationToken cancellationToken = default) =>
        publisher.PublishAsync("plan.drafted", floor, new { floor }, cancellationToken);
}
