using System.Text.Json;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// Last MQTT messages in memory, for the technical screen "Tin nhắn MQTT" (GET /dev/mqtt-messages).
/// Nothing is stored in the database; a restart empties it.
/// </summary>
public sealed class MqttMessageLog
{
    private const int Capacity = 400;
    private readonly LinkedList<MqttLogEntry> entries = new();
    private readonly object gate = new();

    public void Add(string direction, string topic, string payload)
    {
        JsonElement body;
        try { body = JsonDocument.Parse(payload).RootElement.Clone(); }
        catch (JsonException) { body = JsonSerializer.SerializeToElement(payload); }
        var entry = new MqttLogEntry(DateTime.UtcNow, direction, topic, body);
        lock (gate)
        {
            entries.AddLast(entry);
            if (entries.Count > Capacity) entries.RemoveFirst();
        }
    }

    /// <summary>Newest first. Periodic state messages are left out unless includeState.</summary>
    public IReadOnlyList<MqttLogEntry> Latest(int count, bool includeState)
    {
        lock (gate)
            return entries.Reverse().Where(entry => includeState || !entry.Topic.EndsWith("/state", StringComparison.Ordinal)).Take(count).ToList();
    }
}

/// <summary>direction: "IN" (robot → backend) or "OUT" (backend → robot).</summary>
public sealed record MqttLogEntry(DateTime At, string Direction, string Topic, JsonElement Payload);
