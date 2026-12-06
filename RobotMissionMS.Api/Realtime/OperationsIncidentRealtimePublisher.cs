using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;

namespace RobotMissionMS.Api.Realtime;

/// <summary>incident.created / incident.updated, then robot.updated for the robots whose incident marker or state changed.</summary>
public sealed class OperationsIncidentRealtimePublisher(IOperationsRealtimePublisher publisher, IRobotService robots, RobotLiveStore store, RobotLivePublisher live,
    ILogger<OperationsIncidentRealtimePublisher> logger) : IIncidentRealtimePublisher
{
    public async Task PublishCreatedAsync(string? floor, IncidentRealtimeUpdate update, CancellationToken cancellationToken = default)
    {
        await publisher.PublishAsync("incident.created", floor, update, cancellationToken);
        await PublishRobotsAsync(update, cancellationToken);
    }

    public async Task PublishUpdatedAsync(string? floor, IncidentRealtimeUpdate update, CancellationToken cancellationToken = default)
    {
        await publisher.PublishAsync("incident.updated", floor, update, cancellationToken);
        await PublishRobotsAsync(update, cancellationToken);
    }

    // The robot catalog is read again every 3 seconds; the map should not wait for it. The change is committed already,
    // so a failed refresh only delays the marker until that next read.
    private async Task PublishRobotsAsync(IncidentRealtimeUpdate update, CancellationToken cancellationToken)
    {
        if (update.Robots.Count == 0) return;
        try
        {
            var result = await robots.GetRobotsAsync(new RobotListQuery(), null, cancellationToken);
            if (!result.IsSuccess) return;
            foreach (var robot in result.Response!.Where(robot => update.Robots.Contains(robot.RobotCode)))
                if (store.Update(robot) is { } view) await live.PublishAsync(view);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "robot.updated after incident {Incident} could not be published.", update.Id);
        }
    }
}
