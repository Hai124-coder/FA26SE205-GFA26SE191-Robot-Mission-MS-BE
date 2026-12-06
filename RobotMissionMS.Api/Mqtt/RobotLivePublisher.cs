using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>Map heights and location names needed to describe a robot without a database query.</summary>
public sealed class RobotLiveCatalog
{
    public volatile int LowBatteryPercent = 20;
    public volatile IReadOnlyDictionary<string, double> MapHeights = new Dictionary<string, double>();
    public volatile IReadOnlyDictionary<string, string> LocationNames = new Dictionary<string, string>();

    /// <summary>Set after a map, floor or location changes so RobotCatalogWorker reloads on its next round, not a minute later.</summary>
    public volatile bool Stale;
}

public sealed class RobotLivePublisher(IRobotStateRealtimePublisher realtime, RobotLiveCatalog catalog, ILogger<RobotLivePublisher> logger)
{
    public async Task PublishAsync(RobotLiveView view)
    {
        try { await realtime.PublishUpdatedAsync(view.Robot.Floor, view.Robot.ToFrontendRobot(view, catalog)); }
        catch (Exception exception) { logger.LogError(exception, "robot.updated of {RobotCode} could not be published.", view.Robot.RobotCode); }
    }
}
