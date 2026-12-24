namespace RobotMissionMS.Api.Mqtt;

/// <summary>A message seen on the broker: when, topic and the payload text as it was sent.</summary>
public sealed record MqttMessageEntry(DateTime ReceivedAt, string Topic, string Payload);

/// <summary>
/// The last messages under rmms/#, in memory only, for the MQTT screen of the Administrator (S.mqtt of engine.js): 400 periodic states and 400 others,
/// kept apart because every robot sends a state each second and an order would be gone after a minute.
/// </summary>
public sealed class MqttMessageLog
{
    public const int Capacity = 400;
    private readonly Queue<(long Number, MqttMessageEntry Entry)> states = new(), others = new();
    private readonly object gate = new();
    private long number;

    public void Add(MqttMessageEntry entry)
    {
        lock (gate)
        {
            var kept = IsState(entry.Topic) ? states : others;
            kept.Enqueue((number++, entry));
            while (kept.Count > Capacity) kept.Dequeue();
        }
    }

    /// <summary>Newest first. The periodic robot state (topic …/state) is left out unless asked for, as on the mock screen.</summary>
    public IReadOnlyList<MqttMessageEntry> Recent(int count, bool includeState)
    {
        lock (gate)
            return (includeState ? others.Concat(states) : others).OrderByDescending(kept => kept.Number).Take(count).Select(kept => kept.Entry).ToList();
    }

    public static bool IsState(string topic) => topic.EndsWith("/state", StringComparison.Ordinal);

    /// <summary>Order and command go from the backend to a robot; everything else comes from the robots or the simulator.</summary>
    public static bool ToRobot(string topic) => topic.EndsWith("/order", StringComparison.Ordinal) || topic.EndsWith("/command", StringComparison.Ordinal);
}
