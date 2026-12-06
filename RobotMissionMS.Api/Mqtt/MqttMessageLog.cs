namespace RobotMissionMS.Api.Mqtt;

/// <summary>A message seen on the broker: when, topic and the payload text as it was sent.</summary>
public sealed record MqttMessageEntry(DateTime ReceivedAt, string Topic, string Payload);

/// <summary>The last 400 messages under rmms/#, in memory only, for the MQTT screen of the Administrator (S.mqtt of engine.js).</summary>
public sealed class MqttMessageLog
{
    public const int Capacity = 400;
    private readonly Queue<MqttMessageEntry> messages = new();
    private readonly object gate = new();

    public void Add(MqttMessageEntry entry)
    {
        lock (gate)
        {
            messages.Enqueue(entry);
            while (messages.Count > Capacity) messages.Dequeue();
        }
    }

    /// <summary>Newest first. The periodic robot state (topic …/state) is left out unless asked for, as on the mock screen.</summary>
    public IReadOnlyList<MqttMessageEntry> Recent(int count, bool includeState)
    {
        lock (gate)
            return messages.Reverse().Where(entry => includeState || !IsState(entry.Topic)).Take(count).ToList();
    }

    public static bool IsState(string topic) => topic.EndsWith("/state", StringComparison.Ordinal);

    /// <summary>Order and command go from the backend to a robot; everything else comes from the robots or the simulator.</summary>
    public static bool ToRobot(string topic) => topic.EndsWith("/order", StringComparison.Ordinal) || topic.EndsWith("/command", StringComparison.Ordinal);
}
