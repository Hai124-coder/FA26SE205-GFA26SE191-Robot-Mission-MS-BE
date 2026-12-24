using System.Text.Json;
using System.Text.Json.Serialization;

namespace RobotMissionMS.Api.Mqtt;

// Inbound payloads of contracts/mqtt.md v0.5 (Simulator-AI repository).
public sealed record RobotStateMessage(string RobotId, [property: JsonPropertyName("ts")] DateTimeOffset Timestamp, double X, double Y,
    double Theta, int Battery, double Speed, string Status, string? OrderId = null, string? NextNodeId = null, int? AtStopSeq = null,
    string? AtNodeId = null, string? Error = null, bool? Synced = null, IReadOnlyList<RobotCompartmentMessage>? Compartments = null,
    RobotWaitMessage? Wait = null, string? StoppedBy = null)
{
    /// <summary>STOP was pressed by a person, not sent by an incident (contracts/mqtt.md v1.4).</summary>
    [JsonIgnore] public bool StoppedByPerson => Error == "OPERATOR_STOP" && StoppedBy == "OPERATOR";

    /// <summary>False only while a freshly started robot still waits for INIT; robots without the field are synced.</summary>
    [JsonIgnore] public bool IsSynced => Synced ?? true;

    public bool IsValidFor(string robotCode) => RobotId == robotCode && Timestamp != default && Battery is >= 0 and <= 100
        && double.IsFinite(X) && double.IsFinite(Y) && Speed >= 0
        && Status is "IDLE" or "MOVING" or "AT_STOP" or "RETURNING" or "CHARGING" or "ERROR";
}

public sealed record RobotCompartmentMessage(int Slot, bool Occupied, string? TaskId);
public sealed record RobotWaitMessage(int StopSeq, string Expect, IReadOnlyList<int>? Slots, string Phase, int LeftSec, int? TimeoutSec = null);
public sealed record RobotConnectionMessage(string RobotId, string Connection);

/// <summary>
/// A message of the event topic, or an event the backend derives from the states (Derived). Status: the status reported with a derived event
/// (RETURNED to CHARGING or IDLE). Button: A2, someone pressed the button before the robot left.
/// </summary>
public sealed record RobotEventMessage(string RobotId, [property: JsonPropertyName("ts")] DateTimeOffset Timestamp, string Type,
    string? OrderId = null, int? StopSeq = null, string? By = null, string? Action = null, IReadOnlyList<string>? TaskIds = null,
    int? Slot = null, bool? Occupied = null, string? TaskId = null, int? Battery = null, string? Error = null,
    string? Command = null, string? CommandId = null, string? Status = null, bool? Button = null)
{
    /// <summary>Made by the backend, never accepted from the wire.</summary>
    [JsonIgnore] public bool IsDerived => Type is "STARTED" or "ARRIVED" or "RETURNED" or "RECONNECTED" or "FAULTED" or "RESTARTED" or "STALLED";
}

public static class RobotMessageJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
