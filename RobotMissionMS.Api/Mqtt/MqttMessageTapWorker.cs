using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// Listens to rmms/# with its own client and keeps what the broker carries in MqttMessageLog, the orders and commands of the backend included.
/// Retained messages replayed on subscribe are old and are skipped. Nothing here acts on a message.
/// </summary>
public sealed class MqttMessageTapWorker(IOptions<MqttOptions> options, MqttMessageLog log, TimeProvider clock, ILogger<MqttMessageTapWorker> logger)
    : BackgroundService
{
    private readonly MqttOptions settings = options.Value;
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.Host)) return;
        client.ApplicationMessageReceivedAsync += args =>
        {
            if (!args.ApplicationMessage.Retain)
                log.Add(new MqttMessageEntry(clock.GetUtcNow().UtcDateTime, args.ApplicationMessage.Topic, args.ApplicationMessage.ConvertPayloadToString() ?? string.Empty));
            return Task.CompletedTask;
        };
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!client.IsConnected)
                {
                    var builder = new MqttClientOptionsBuilder().WithClientId($"{settings.ClientId}-tap").WithTcpServer(settings.Host, settings.Port).WithCleanSession(true);
                    if (!string.IsNullOrWhiteSpace(settings.Username)) builder.WithCredentials(settings.Username, settings.Password);
                    if (settings.UseTls) builder.WithTlsOptions(tls => tls.UseTls());
                    await client.ConnectAsync(builder.Build(), stoppingToken);
                    await client.SubscribeAsync("rmms/#", MqttQualityOfServiceLevel.AtMostOnce, stoppingToken);
                    logger.LogInformation("MQTT tap subscribed to rmms/# at {Host}:{Port}.", settings.Host, settings.Port);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "MQTT tap connection failed; retrying.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    public override void Dispose()
    {
        client.Dispose();
        base.Dispose();
    }
}
