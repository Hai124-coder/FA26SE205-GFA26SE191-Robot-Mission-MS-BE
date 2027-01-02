using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Dispatch;

/// <summary>
/// Looks at every floor as soon as something happened there, and again when a robot is due to leave. Floors do not wait for each other:
/// each has its own scope, so a slow answer of the AI for one floor holds nobody else back.
/// </summary>
public sealed class DispatchWorker(IServiceScopeFactory scopes, DispatchBoard board, TimeProvider clock, ILogger<DispatchWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(500), FloorsFresh = TimeSpan.FromSeconds(10), AfterError = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, Task> running = new(StringComparer.Ordinal);
    private IReadOnlyList<string> floors = [];
    private DateTime floorsReadAt = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = clock.GetUtcNow().UtcDateTime;
                if (now - floorsReadAt > FloorsFresh)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    floors = await scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>().Zones.AsNoTracking().Where(zone => zone.IsActive).Select(zone => zone.Code).ToListAsync(stoppingToken);
                    floorsReadAt = now;
                }
                foreach (var floor in floors)
                    if ((!running.TryGetValue(floor, out var task) || task.IsCompleted) && board.TakeDue(floor, now)) running[floor] = LookAsync(floor, stoppingToken);
                await Task.Delay(Pause, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogError(exception, "The floors could not be read; it is tried again.");
                await Task.Delay(AfterError, stoppingToken);
            }
        }
        await Task.WhenAll(running.Values);
    }

    private async Task LookAsync(string floor, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IDispatchService>().RunAsync(floor, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Floor {Floor} could not be dispatched; it is tried again.", floor);
            await Task.Delay(AfterError, CancellationToken.None);
            board.Wake(floor);
        }
    }
}
