using RobotMissionMS.Api.Development;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Trips.Services;

namespace RobotMissionMS.Api.Extensions;

public static class PlanServiceCollectionExtensions
{
    public static IServiceCollection AddPlanServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IPlanReadService, PlanReadService>();
        services.AddScoped<IPlanCommandService, PlanCommandService>();
        services.AddScoped<ITripExecutionService, TripExecutionService>();

        // AI scheduler (contracts/ai-api.md). AiScheduler:Enabled=false or no section: plans use the fallback algorithm only.
        var ai = configuration.GetSection("AiScheduler").Get<AiPlannerOptions>() ?? new AiPlannerOptions();
        if (ai.Enabled)
        {
            services.AddSingleton(ai);
            services.AddSingleton<IAiOutage, DevelopmentAiOutage>();
            services.AddHttpClient<IAiPlannerClient, AiPlannerClient>();
        }
        return services;
    }
}

/// <summary>aiDown of PATCH /dev/state (Development only): the demo can show the fallback without stopping the AI service.</summary>
public sealed class DevelopmentAiOutage(DevelopmentFixtureState state, IHostEnvironment environment) : IAiOutage
{
    public bool IsDown => environment.IsDevelopment() && state.Get().AiDown;
}
