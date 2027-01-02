using RobotMissionMS.Api.Ai;
using RobotMissionMS.Api.Dispatch;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Trips.Services;

namespace RobotMissionMS.Api.Extensions;

public static class PlanServiceCollectionExtensions
{
    public static IServiceCollection AddPlanServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AiOptions>(configuration.GetSection("Ai"));
        services.AddHttpClient<IAiScheduler, HttpAiScheduler>(client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddScoped<IAiDownReporter, AiDownReporter>();
        services.AddScoped<IPlanReadService, PlanReadService>();
        services.AddSingleton<DispatchBoard>();
        services.AddSingleton<IDispatchSignal>(provider => provider.GetRequiredService<DispatchBoard>());
        services.AddScoped<IDispatchService, DispatchService>();
        services.AddScoped<IDispatchReadService, DispatchReadService>();
        services.AddHostedService<DispatchWorker>();
        services.AddScoped<ITripExecutionService, TripExecutionService>();
        return services;
    }
}
