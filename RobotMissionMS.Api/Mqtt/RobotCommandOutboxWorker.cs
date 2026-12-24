using Microsoft.Extensions.Options;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>Wakes the outbox worker: an emergency stop leaves at once instead of at the next poll (up to PollIntervalSeconds later).</summary>
public sealed class RobotCommandOutboxSignal
{
    private readonly SemaphoreSlim due = new(0, 1);

    public void Wake()
    {
        try { due.Release(); }
        catch (SemaphoreFullException) { } // already awake
    }

    /// <summary>True when woken, false after the interval.</summary>
    public Task<bool> WaitAsync(TimeSpan interval, CancellationToken cancellationToken) => due.WaitAsync(interval, cancellationToken);
}

public sealed class RobotCommandOutboxWorker(RobotCommandOutboxProcessor processor, RobotCommandOutboxSignal signal, IOptions<MqttOptions> options,
    ILogger<RobotCommandOutboxWorker> logger) : BackgroundService
{
    private readonly MqttOptions settings = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled) { logger.LogInformation("MQTT outbox worker is disabled."); return; }
        if (string.IsNullOrWhiteSpace(settings.Host)) { logger.LogError("MQTT outbox worker is enabled but Mqtt:Host is empty."); return; }
        var interval = TimeSpan.FromSeconds(Math.Clamp(settings.PollIntervalSeconds, 1, 60));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await processor.ResendUnconfirmedAsync(stoppingToken);
                for (var index = 0; index < Math.Clamp(settings.BatchSize, 1, 100); index++)
                    if (!await processor.ProcessOneAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "MQTT outbox worker cycle failed."); }
            await signal.WaitAsync(interval, stoppingToken);
        }
    }

}
