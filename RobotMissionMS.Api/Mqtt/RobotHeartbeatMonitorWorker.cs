using Microsoft.Extensions.Options;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>Checks the heartbeats and the broker link twice a second (RobotConnectionMonitor).</summary>
public sealed class RobotHeartbeatMonitorWorker(RobotConnectionMonitor monitor, IOptions<MqttOptions> options,
    ILogger<RobotHeartbeatMonitorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await monitor.TickAsync(stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested) { logger.LogError(exception, "Connection check failed."); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
