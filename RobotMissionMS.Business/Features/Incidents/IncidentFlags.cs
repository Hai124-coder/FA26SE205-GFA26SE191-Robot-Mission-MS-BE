using System.Text.Json;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Incidents;

/// <summary>
/// State of engine.js that has no column of its own is read back from the timeline: asFault and waitConn are the Operator choices,
/// selfFailed the change from SELF to DECIDE, a try of the robot a SELF to SELF entry, and the detection entry keeps what was known when raised.
/// </summary>
internal static class IncidentFlags
{
    public static bool AsFault(IEnumerable<AlertTimelineEntry> entries) => Chose(entries, IncidentAction.AsFault) || Detected(entries).AsFault == true;
    public static bool WaitConn(IEnumerable<AlertTimelineEntry> entries) => Chose(entries, IncidentAction.WaitConn);
    public static bool CargoUnsure(IEnumerable<AlertTimelineEntry> entries) => Detected(entries).CargoUnsure == true && !Chose(entries, IncidentAction.AsFault);

    public static bool SelfFailed(IEnumerable<AlertTimelineEntry> entries) =>
        entries.Any(entry => entry.EventType == IncidentTimelineEventType.PhaseChanged && entry.FromPhase == IncidentPhase.Self && entry.ToPhase == IncidentPhase.Decide);

    public static int SelfTries(IEnumerable<AlertTimelineEntry> entries) =>
        entries.Count(entry => entry.EventType == IncidentTimelineEventType.PhaseChanged && entry.FromPhase == IncidentPhase.Self && entry.ToPhase == IncidentPhase.Self);

    public static Detection Detected(IEnumerable<AlertTimelineEntry> entries)
    {
        var json = entries.Where(entry => entry.EventType == IncidentTimelineEventType.Detected && entry.PayloadJson is not null).Select(entry => entry.PayloadJson).FirstOrDefault();
        return json is null ? new Detection(null, null, null) : JsonSerializer.Deserialize<Detection>(json, Json) ?? new Detection(null, null, null);
    }

    public static string Payload(Detection detection) => JsonSerializer.Serialize(detection, Json);

    /// <summary>The robot reported it cleared the way on its own (RECOVERED of Webots).</summary>
    public const string ClearedPayload = "{\"cleared\":true}";
    // jsonb gives the text back reformatted.
    public static bool Cleared(IEnumerable<AlertTimelineEntry> entries) => entries.Any(entry => entry.PayloadJson?.Contains("\"cleared\"") == true);

    private static bool Chose(IEnumerable<AlertTimelineEntry> entries, IncidentAction action) =>
        entries.Any(entry => entry.EventType == IncidentTimelineEventType.ActionRequested && entry.Action == action);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>StopLocation: department of A1 and A4. SelfFixSucceeds: how the robot's own tries end (B3, B7). AsFault: raised as a broken robot (B6 under 10 %).
    /// CargoUnsure: messages of the robot got lost before it was raised.</summary>
    public sealed record Detection(string? StopLocation, bool? SelfFixSucceeds, bool? AsFault, bool? CargoUnsure = null);
}
