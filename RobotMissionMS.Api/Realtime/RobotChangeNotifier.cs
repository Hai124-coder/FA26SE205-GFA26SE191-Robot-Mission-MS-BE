using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;

namespace RobotMissionMS.Api.Realtime;

/// <summary>
/// After a robot or robot type was changed on SC-05 or SC-14: the live store takes the new rows at once (a new robot appears, a deleted one
/// disappears), robot.updated goes to the floor and robots.changed tells every page to reload robots and robot types.
/// </summary>
public sealed class RobotChangeNotifier(IRobotService robots, RobotLiveStore store, RobotLivePublisher live, IOperationsRealtimePublisher realtime,
    ILogger<RobotChangeNotifier> logger)
{
    public async Task ChangedAsync(string? code, string? floor)
    {
        try
        {
            var result = await robots.GetRobotsAsync(new RobotListQuery(), null);
            if (result.IsSuccess)
            {
                store.SetRobots(result.Response!);
                if (result.Response!.FirstOrDefault(robot => robot.RobotCode == code) is { } item && store.Update(item) is { } view)
                    await live.PublishAsync(view);
            }
            await realtime.PublishAsync("robots.changed", null, new { robot = code, floor });
        }
        catch (Exception exception) { logger.LogError(exception, "robots.changed of {RobotCode} could not be published.", code); }
    }
}
