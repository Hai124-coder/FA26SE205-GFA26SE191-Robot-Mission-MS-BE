using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;

namespace RobotMissionMS.Api.Contracts;

/// <summary>robotDto of every robot of a floor (all floors with null), as GET /robots returns it, for screens that embed robots.</summary>
public sealed class FrontendRobotLookup(IRobotService robots, RobotLiveStore live, RobotLiveCatalog catalog)
{
    public int LowBatteryPercent => catalog.LowBatteryPercent;

    public async Task<IReadOnlyDictionary<string, FrontendRobot>> ForFloorAsync(string? floor, CancellationToken cancellationToken)
    {
        var result = await robots.GetRobotsAsync(new RobotListQuery(), floor, cancellationToken);
        if (!result.IsSuccess) return new Dictionary<string, FrontendRobot>();
        return result.Response!.ToDictionary(robot => robot.RobotCode, robot => robot.ToFrontendRobot(live.Find(robot.RobotCode), catalog));
    }
}
