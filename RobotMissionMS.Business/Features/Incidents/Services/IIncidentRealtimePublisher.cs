namespace RobotMissionMS.Business.Features.Incidents.Services;

public interface IIncidentRealtimePublisher
{
    Task PublishCreatedAsync(string? floor, IncidentRealtimeUpdate update, CancellationToken cancellationToken = default);
    Task PublishUpdatedAsync(string? floor, IncidentRealtimeUpdate update, CancellationToken cancellationToken = default);
}

/// <summary>Robots: codes of the robots whose map marker changed (the robot of the incident, a replacement robot).</summary>
public sealed record IncidentRealtimeUpdate(string Id, string Type, string Status, string Phase, string? RobotId, IReadOnlyList<string> Robots);
