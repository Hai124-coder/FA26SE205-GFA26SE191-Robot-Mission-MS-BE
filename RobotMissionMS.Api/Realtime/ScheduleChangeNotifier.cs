namespace RobotMissionMS.Api.Realtime;

/// <summary>schedules.changed: a schedule was created, changed, switched or deleted, or one of its runs got a robot. SC-15 reloads.</summary>
public sealed class ScheduleChangeNotifier(IOperationsRealtimePublisher realtime, ILogger<ScheduleChangeNotifier> logger)
{
    public async Task ChangedAsync(string? schedule)
    {
        try { await realtime.PublishAsync("schedules.changed", null, new { schedule }); }
        catch (Exception exception) { logger.LogError(exception, "schedules.changed of {Schedule} could not be published.", schedule); }
    }
}
