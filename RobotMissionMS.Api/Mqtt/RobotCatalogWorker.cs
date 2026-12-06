using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RobotMissionMS.Business.Features.Configuration.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>Reads business data of the robots (state, trip, home, slots) into memory every few seconds. Read only.</summary>
public sealed class RobotCatalogWorker(IServiceScopeFactory scopes, RobotLiveStore store, RobotLiveCatalog catalog,
    IOptions<MqttOptions> options, ILogger<RobotCatalogWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        var catalogAt = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (catalog.Stale || DateTime.UtcNow - catalogAt > TimeSpan.FromMinutes(1))
                {
                    catalog.Stale = false;
                    var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
                    catalog.MapHeights = await db.MapVersions.AsNoTracking().Where(x => x.Status == MapVersionStatus.Published)
                        .Select(x => new { x.Zone.Code, x.HeightM }).ToDictionaryAsync(x => x.Code, x => x.HeightM, stoppingToken);
                    catalog.LocationNames = (await db.Locations.AsNoTracking().Select(x => new { x.Code, x.Name }).ToListAsync(stoppingToken))
                        .GroupBy(x => x.Code).ToDictionary(x => x.Key, x => x.First().Name);
                    var configuration = await scope.ServiceProvider.GetRequiredService<IConfigurationService>().GetAsync(stoppingToken);
                    catalog.LowBatteryPercent = configuration.WarningBatteryPercent;
                    catalogAt = DateTime.UtcNow;
                }
                var result = await scope.ServiceProvider.GetRequiredService<IRobotService>()
                    .GetRobotsAsync(new RobotListQuery(), null, stoppingToken);
                if (result.IsSuccess) store.SetRobots(result.Response!);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Robot catalog refresh failed."); }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }
}
