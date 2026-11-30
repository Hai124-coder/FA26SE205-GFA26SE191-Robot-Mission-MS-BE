using RobotMissionMS.Business.Features.Schedules.Services;
using RobotMissionMS.Api.Schedules;

namespace RobotMissionMS.Api.Extensions;

public static class ScheduleServiceCollectionExtensions
{
    public static IServiceCollection AddScheduleServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IScheduleService, ScheduleService>();
        services.AddScoped<ScheduledRouteDispatchService>();
        services.AddScoped<ScheduleRunProcessor>();
        // Off in Development until docs/06 A6 is fixed: scheduled trips leave robots stuck ON_TRIP.
        if (configuration.GetValue("Schedules:Enabled", true))
            services.AddHostedService<ScheduleWorker>();
        return services;
    }
}
