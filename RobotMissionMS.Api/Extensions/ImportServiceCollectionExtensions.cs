using RobotMissionMS.Api.Imports;

namespace RobotMissionMS.Api.Extensions;

public static class ImportServiceCollectionExtensions
{
    public static IServiceCollection AddImportServices(this IServiceCollection services)
    {
        services.AddScoped<IImportService, ImportService>();
        services.AddSingleton<IExcelImportParser, ExcelImportParser>();
        services.AddHostedService<HospitalFileArrivalWorker>();
        return services;
    }
}
