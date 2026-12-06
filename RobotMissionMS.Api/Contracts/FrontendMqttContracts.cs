using System.Text.Json;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Common;

namespace RobotMissionMS.Api.Contracts;

public sealed record FrontendMqttMessagesResponse(IReadOnlyList<FrontendMqttMessage> Items)
{
    public const int Limit = 80;
}

/// <summary>One row of pgMqtt of engine.js: t is HH:MM:SS, dir the arrow the mock shows, payload the JSON sent (text when it is not JSON).</summary>
public sealed record FrontendMqttMessage(string T, string Dir, string Topic, JsonElement Payload);

public static class FrontendMqttContractMapper
{
    public static FrontendMqttMessage ToFrontend(this MqttMessageEntry entry) => new(VietnamTime.Local(entry.ReceivedAt).ToString("HH':'mm':'ss"),
        MqttMessageLog.ToRobot(entry.Topic) ? "→ robot" : "← robot", entry.Topic, Parse(entry.Payload));

    private static JsonElement Parse(string payload)
    {
        try { return JsonDocument.Parse(payload).RootElement.Clone(); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(payload); }
    }
}
