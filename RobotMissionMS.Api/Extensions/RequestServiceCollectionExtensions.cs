using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.DataAccess.Repositories.Implementations;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Api.Extensions;

public static class RequestServiceCollectionExtensions
{
    public static IServiceCollection AddRequestServices(this IServiceCollection services)
    {
        services.AddScoped<IRequestCatalogRepository, RequestCatalogRepository>();
        services.AddScoped<MissionWriter>();
        services.AddScoped<IRequestService, RequestService>();
        return services;
    }
}
