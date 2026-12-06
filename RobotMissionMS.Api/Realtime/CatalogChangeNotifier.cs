using RobotMissionMS.Api.Mqtt;

namespace RobotMissionMS.Api.Realtime;

/// <summary>
/// catalog.changed: an item, a mission type or the configuration changed and every page reloads them. A new configuration also takes effect at once:
/// the robot catalog reads the low battery threshold again and the connection monitor the heartbeat timeout, instead of up to a minute later.
/// The planner, the queue and the schedule worker read the settings on every use.
/// </summary>
public sealed class CatalogChangeNotifier(IOperationsRealtimePublisher realtime, RobotLiveCatalog catalog, RobotConnectionMonitor monitor,
    ILogger<CatalogChangeNotifier> logger)
{
    public async Task ChangedAsync(string kind)
    {
        if (kind == "config")
        {
            catalog.Stale = true;
            monitor.ReloadSettings();
        }
        try { await realtime.PublishAsync("catalog.changed", null, new { kind }); }
        catch (Exception exception) { logger.LogError(exception, "catalog.changed of {Kind} could not be published.", kind); }
    }
}
