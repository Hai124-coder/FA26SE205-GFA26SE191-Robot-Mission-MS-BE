using Microsoft.Extensions.Options;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>Marks robots offline when no state was received within the heartbeat timeout.</summary>
public sealed class RobotHeartbeatMonitorWorker(RobotLiveStore store, RobotLivePublisher live, IOptions<MqttOptions> options,
    ILogger<RobotHeartbeatMonitorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.Value.HeartbeatTimeoutSeconds, 1, 300));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                foreach (var view in store.MarkStaleOffline(timeout))
                {
                    logger.LogWarning("Robot {RobotCode} is offline: no state for {Seconds} seconds.", view.Robot.RobotCode, timeout.TotalSeconds);
                    await live.PublishAsync(view);
                }
        }
        catch (OperationCanceledException) { }
    }
}
