using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;

namespace RobotMissionMS.Api.Extensions;

public static class MqttServiceCollectionExtensions
{
    public static IServiceCollection AddMqttOutbox(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MqttOptions>(configuration.GetSection("Mqtt"));
        services.AddSingleton<IRobotCommandPublisher, MqttRobotCommandPublisher>();
        services.AddSingleton<RobotCommandOutboxProcessor>();
        services.AddSingleton<RobotCommandOutboxSignal>();
        services.Configure<TelemetryOptions>(configuration.GetSection("Telemetry"));
        services.AddSingleton<RobotLiveStore>();
        services.AddSingleton<RobotLiveCatalog>();
        services.AddSingleton<RobotLivePublisher>();
        services.AddSingleton<RobotConnectionMonitor>();
        services.AddScoped<FrontendRobotLookup>();
        services.AddSingleton<RobotEventQueue>();
        services.AddSingleton<MqttMessageLog>();
        services.AddHostedService<RobotCommandOutboxWorker>();
        services.AddHostedService<RobotCatalogWorker>();
        services.AddHostedService<RobotMqttSubscriberWorker>();
        services.AddHostedService<RobotHeartbeatMonitorWorker>();
        services.AddHostedService<RobotStatePersistenceWorker>();
        services.AddHostedService<RobotEventWorker>();
        services.AddHostedService<TelemetryCleanupWorker>();
        services.AddHostedService<MqttMessageTapWorker>();
        return services;
    }
}
