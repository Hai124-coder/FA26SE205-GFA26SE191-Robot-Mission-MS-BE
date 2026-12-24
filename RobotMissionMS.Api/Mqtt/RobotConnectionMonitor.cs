using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// The timers the backend owns (contracts/mqtt.md): a robot silent longer than the heartbeat timeout is offline and raises DISCONNECTED (B5);
/// the backend's own link to the broker gone that long raises one BROKER_DOWN instead (E4). The timeout is the setting the Admin edits.
/// A robot that is free while its trip stays open is reported as STALLED, behind the events it sent before.
/// </summary>
public sealed class RobotConnectionMonitor(IServiceScopeFactory scopes, RobotLiveStore store, RobotLivePublisher live, RobotEventQueue events,
    IOptions<MqttOptions> options, ILogger<RobotConnectionMonitor> logger)
{
    private static readonly TimeSpan StalledAfter = TimeSpan.FromSeconds(15);
    private const string HeartbeatKey = "Robot.HeartbeatTimeoutSeconds";
    private static readonly TimeSpan SettingRefresh = TimeSpan.FromMinutes(1);
    private TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(options.Value.HeartbeatTimeoutSeconds, 1, 300));
    private DateTime settingReadAt = DateTime.MinValue;
    private volatile bool reload;

    /// <summary>Called after the Admin saved the configuration: the next tick reads the heartbeat timeout again.</summary>
    public void ReloadSettings() => reload = true;

    public TimeSpan Timeout => timeout;

    public async Task TickAsync(CancellationToken ct)
    {
        await RefreshTimeoutAsync(ct);
        foreach (var view in store.MarkStaleOffline(timeout))
        {
            logger.LogWarning("Robot {RobotCode} is offline: no state for {Seconds} seconds.", view.Robot.RobotCode, timeout.TotalSeconds);
            await live.PublishAsync(view);
        }
        if (store.TakeBrokerDown(timeout, out var changed))
        {
            foreach (var view in changed) await live.PublishAsync(view);
            if (!await RaiseAsync(new RaiseIncidentRequest
                {
                    Type = "BROKER_DOWN", Alert = true, Proposal = IncidentAction.BrokerUp,
                    Why = $"mất kết nối tới MQTT broker quá {timeout.TotalSeconds:0} giây, không nhận được heartbeat nào"
                }, ct))
                store.UnreportBroker();
        }
        foreach (var item in store.TakeStalled(StalledAfter)) events.Enqueue(item);
        foreach (var view in store.TakeDisconnected(timeout))
        {
            if (!await RaiseAsync(new RaiseIncidentRequest { Type = "DISCONNECTED", RobotId = view.Robot.Id, SkipIfOpen = true }, ct))
            {
                store.Unreport(view.Robot.RobotCode);
                continue;
            }
            // The robot may have reported again while the incident was being written: its RECONNECTED then found nothing to close.
            if (store.Find(view.Robot.RobotCode) is { IsConnected: true }) await CloseReconnectedAsync(view.Robot.Id, view.Robot.RobotCode, ct);
        }
    }

    private async Task CloseReconnectedAsync(Guid robotId, string robotCode, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IIncidentCommandService>().RobotReconnectedAsync(robotId, ct);
            logger.LogInformation("Robot {RobotCode} reported again while DISCONNECTED was written; the incident is closed.", robotCode);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogError(exception, "DISCONNECTED of {RobotCode} could not be closed after the robot came back.", robotCode);
        }
    }

    private async Task<bool> RaiseAsync(RaiseIncidentRequest request, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<IIncidentCommandService>().RaiseAsync(request, ct);
            if (result.IsSuccess) logger.LogWarning("{Type} raised as {Code}.", request.Type, result.Code);
            return result.IsSuccess;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogError(exception, "{Type} could not be raised; it is tried again.", request.Type);
            return false;
        }
    }

    private async Task RefreshTimeoutAsync(CancellationToken ct)
    {
        if (!reload && store.Now - settingReadAt < SettingRefresh) return;
        reload = false;
        settingReadAt = store.Now;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var text = await scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>().SystemSettings.AsNoTracking()
                .Where(setting => setting.Key == HeartbeatKey).Select(setting => setting.Value).SingleOrDefaultAsync(ct);
            if (int.TryParse(text, out var seconds)) timeout = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 300));
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Heartbeat timeout setting could not be read; keeping {Seconds} seconds.", timeout.TotalSeconds);
        }
    }
}
