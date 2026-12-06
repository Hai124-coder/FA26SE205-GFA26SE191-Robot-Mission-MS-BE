using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

public sealed class TelemetryOptions
{
    public bool CleanupEnabled { get; init; }
    public int RetentionDays { get; init; } = 7;
}

/// <summary>Deletes telemetry older than the retention period, once per hour and in small batches.</summary>
public sealed class TelemetryCleanupWorker(IServiceScopeFactory scopes, IOptions<TelemetryOptions> options,
    ILogger<TelemetryCleanupWorker> logger) : BackgroundService
{
    private const int BatchSize = 2000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.CleanupEnabled) { logger.LogInformation("Telemetry cleanup is disabled."); return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
                var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, options.Value.RetentionDays));
                int deleted, total = 0;
                do
                {
                    var ids = db.TelemetrySnapshots.Where(x => x.ReceivedAt < cutoff).OrderBy(x => x.ReceivedAt).Select(x => x.Id).Take(BatchSize);
                    deleted = await db.TelemetrySnapshots.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(stoppingToken);
                    total += deleted;
                } while (deleted == BatchSize);
                if (total > 0) logger.LogInformation("Deleted {Count} telemetry rows received before {Cutoff:o}.", total, cutoff);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Telemetry cleanup failed."); }
            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }
}
