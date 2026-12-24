using System.Text.Json;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using RobotMissionMS.Business.Features.Robots.DTOs;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// Receives state, event and connection messages. The callback only touches memory and SignalR, so messages never pile up
/// behind the database; events are handed to RobotEventWorker through a queue.
/// </summary>
public sealed class RobotMqttSubscriberWorker(IOptions<MqttOptions> options, RobotLiveStore store, RobotLivePublisher live,
    RobotEventQueue events, IRobotCommandPublisher commands, ILogger<RobotMqttSubscriberWorker> logger) : BackgroundService
{
    private readonly MqttOptions settings = options.Value;
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled) { logger.LogInformation("MQTT subscriber is disabled."); return; }
        if (string.IsNullOrWhiteSpace(settings.Host)) { logger.LogError("MQTT subscriber is enabled but Mqtt:Host is empty."); return; }
        // The broker hands over the events of the time the backend was down as soon as it connects: the robots must be known by then.
        try { await store.Loaded.WaitAsync(stoppingToken); }
        catch (OperationCanceledException) { return; }
        client.ApplicationMessageReceivedAsync += HandleAsync;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!client.IsConnected)
                {
                    store.BrokerLost();
                    // A persistent session keeps QoS 1 events for one hour while the backend is down; state is QoS 0 and is not replayed.
                    var builder = new MqttClientOptionsBuilder().WithClientId($"{settings.ClientId}-state").WithTcpServer(settings.Host, settings.Port)
                        .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500).WithCleanSession(false).WithSessionExpiryInterval(3600);
                    if (!string.IsNullOrWhiteSpace(settings.Username)) builder.WithCredentials(settings.Username, settings.Password);
                    if (settings.UseTls) builder.WithTlsOptions(tls => tls.UseTls());
                    await client.ConnectAsync(builder.Build(), stoppingToken);
                    await client.SubscribeAsync("rmms/v1/+/state", MqttQualityOfServiceLevel.AtMostOnce, stoppingToken);
                    await client.SubscribeAsync("rmms/v1/+/event", MqttQualityOfServiceLevel.AtLeastOnce, stoppingToken);
                    await client.SubscribeAsync("rmms/v1/+/connection", MqttQualityOfServiceLevel.AtLeastOnce, stoppingToken);
                    store.BrokerBack();
                    logger.LogInformation("Subscribed to robot state, event and connection at {Host}:{Port}.", settings.Host, settings.Port);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                store.BrokerLost();
                logger.LogError(exception, "MQTT subscriber connection failed; retrying.");
                try { if (client.IsConnected) await client.DisconnectAsync(); } catch (Exception) { /* retried below */ }
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task HandleAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic;
        var parts = topic.Split('/');
        if (parts.Length != 4) return;
        try
        {
            var payload = args.ApplicationMessage.ConvertPayloadToString();
            switch (parts[3])
            {
                case "state": await HandleStateAsync(parts[2], payload); break;
                case "event": HandleEvent(parts[2], payload); break;
                case "connection": await HandleConnectionAsync(parts[2], payload); break;
            }
        }
        catch (JsonException exception) { logger.LogWarning(exception, "Rejected malformed MQTT message on {Topic}.", topic); }
        catch (Exception exception) { logger.LogError(exception, "Failed to handle MQTT message on {Topic}.", topic); }
    }

    private async Task HandleStateAsync(string code, string payload)
    {
        var state = JsonSerializer.Deserialize<RobotStateMessage>(payload, RobotMessageJson.Options);
        if (state is null || !state.IsValidFor(code)) { logger.LogWarning("Rejected invalid state of {RobotCode}.", code); return; }
        var result = store.Accept(state, out var view, out var derived);
        if (result == RobotStateAcceptance.UnknownRobot) { logger.LogDebug("Ignored state of unknown robot {RobotCode}.", code); return; }
        if (result == RobotStateAcceptance.Stale) return;
        foreach (var item in derived) events.Enqueue(item);
        await live.PublishAsync(view!);
        if (store.TakeInit(code) is { } robot) _ = Task.Run(() => SendInitAsync(code, robot.Battery, robot.State, Mode(robot)));
    }

    // Initial-state rule (contracts/mqtt.md): battery, charging and mode come from the database, position comes from the robot.
    private async Task SendInitAsync(string code, int battery, string state, string mode)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { commandId = Guid.NewGuid(), command = "INIT", issuedAt = DateTime.UtcNow,
                battery, status = state == "CHARGING" ? "CHARGING" : "IDLE", mode });
            await commands.PublishAsync($"rmms/v1/{code}/command", payload, CancellationToken.None);
            logger.LogInformation("Sent INIT to {RobotCode}: battery {Battery}, database state {State}, mode {Mode}.", code, battery, state, mode);
        }
        catch (Exception exception) { logger.LogWarning(exception, "INIT for {RobotCode} could not be sent; it is repeated.", code); }
    }

    // SUSPEND, ACTIVATE and MAINTENANCE are decided in the database; a robot that restarts learns them here.
    private static string Mode(RobotListItemResponse robot) =>
        robot.State == "MAINTENANCE" ? "MAINTENANCE" : robot.SuspendRequested || (robot.State == "INACTIVE" && !robot.AwaitingFirstConnection) ? "SUSPENDED" : "ACTIVE";

    private void HandleEvent(string code, string payload)
    {
        var item = JsonSerializer.Deserialize<RobotEventMessage>(payload, RobotMessageJson.Options);
        if (item is null || item.RobotId != code || item.Timestamp == default || string.IsNullOrWhiteSpace(item.Type) || item.IsDerived)
        {
            logger.LogWarning("Rejected invalid event of {RobotCode}.", code);
            return;
        }
        events.Enqueue(item);
    }

    private async Task HandleConnectionAsync(string code, string payload)
    {
        var item = JsonSerializer.Deserialize<RobotConnectionMessage>(payload, RobotMessageJson.Options);
        if (item is null || item.RobotId != code) return;
        // ONLINE is retained and proves nothing by itself; the robot counts as connected from its next state message.
        if (item.Connection != "OFFLINE" || store.MarkOffline(code) is not { } view) return;
        logger.LogWarning("Robot {RobotCode} is offline (MQTT last will).", code);
        await live.PublishAsync(view);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { if (client.IsConnected) await client.DisconnectAsync(); }
        finally { client.Dispose(); }
    }
}
