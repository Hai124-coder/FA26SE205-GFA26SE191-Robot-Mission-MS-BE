using RobotMissionMS.Business.Features.Reports.Services;

namespace RobotMissionMS.Api.Extensions;

public static class ReportServiceCollectionExtensions
{
    public static IServiceCollection AddReportServices(this IServiceCollection services)
    {
        services.AddScoped<ISupervisorReportService, SupervisorReportService>();
        return services;
    }
}
