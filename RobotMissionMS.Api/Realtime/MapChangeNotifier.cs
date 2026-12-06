using RobotMissionMS.Api.Mqtt;

namespace RobotMissionMS.Api.Realtime;

/// <summary>
/// map.changed: a floor, its map, a location or a charging station changed. Every page reloads floors, maps and locations,
/// and the robot catalog (map heights, location names) is read again before the next telemetry.
/// </summary>
public sealed class MapChangeNotifier(IOperationsRealtimePublisher realtime, RobotLiveCatalog catalog, ILogger<MapChangeNotifier> logger)
{
    public async Task ChangedAsync(string floor)
    {
        catalog.Stale = true;
        try { await realtime.PublishAsync("map.changed", null, new { floor }); }
        catch (Exception exception) { logger.LogError(exception, "map.changed of {Floor} could not be published.", floor); }
    }
}
