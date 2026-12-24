using RobotMissionMS.Api.Development;
using RobotMissionMS.Business.Features.Incidents.Services;

namespace RobotMissionMS.Api.Extensions;

public static class IncidentServiceCollectionExtensions
{
    public static IServiceCollection AddIncidentServices(this IServiceCollection services)
    {
        services.AddScoped<IIncidentCommandService, IncidentCommandService>();
        services.AddScoped<IIncidentReadService, IncidentReadService>();
        services.AddScoped<IClosedTripService, ClosedTripService>();
        services.AddScoped<DevelopmentScenarios>();
        services.AddHostedService<IncidentSelfFixWorker>();
        return services;
    }
}
