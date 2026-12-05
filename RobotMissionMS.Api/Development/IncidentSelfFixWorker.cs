using RobotMissionMS.Business.Features.Incidents.Services;

namespace RobotMissionMS.Api.Development;

/// <summary>
/// Plays the tries of a robot clearing its way itself (B3, B7), every 8 seconds. Webots has no obstacles, so only scenarios raise such
/// incidents, and the worker runs in Development only.
/// </summary>
public sealed class IncidentSelfFixWorker(IServiceScopeFactory scopes, IWebHostEnvironment environment, ILogger<IncidentSelfFixWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!environment.IsDevelopment()) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IIncidentCommandService>().AdvanceSelfFixAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "A self-fix try could not be applied.");
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
