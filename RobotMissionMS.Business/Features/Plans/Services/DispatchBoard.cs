using System.Collections.Concurrent;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Tells the dispatch loop that something changed on a floor: an order came in, a robot is back, the Operator decided something.</summary>
public interface IDispatchSignal
{
    void Wake(string floor);
}

/// <summary>
/// What each floor would do next. It is worked out again all the time, so it is kept in memory only; a trip is stored when its robot leaves.
/// </summary>
public sealed class DispatchBoard : IDispatchSignal
{
    private readonly ConcurrentDictionary<string, DispatchPreview> previews = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> woken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, bool> announced = new();

    public void Wake(string floor) => woken[floor] = true;

    public DispatchPreview? Of(string floor) => previews.GetValueOrDefault(floor);

    /// <summary>True when the screens have something new to show.</summary>
    public bool Set(DispatchPreview preview)
    {
        var old = previews.GetValueOrDefault(preview.Floor);
        previews[preview.Floor] = preview;
        return old is null || old.Shown != preview.Shown;
    }

    /// <summary>Somebody woke the floor, or the time has come to look again.</summary>
    public bool TakeDue(string floor, DateTime now) =>
        woken.TryRemove(floor, out _) || previews.GetValueOrDefault(floor) is not { } preview || preview.CheckAt <= now;

    /// <summary>One choice at a time per floor.</summary>
    public SemaphoreSlim Gate(string floor) => gates.GetOrAdd(floor, _ => new SemaphoreSlim(1, 1));

    /// <summary>A mission that will miss its appointment is announced once.</summary>
    public bool AnnounceLate(Guid mission) => announced.TryAdd(mission, true);

    /// <summary>It will be in time again, or it has left the queue.</summary>
    public void ForgetLate(Func<Guid, bool> done)
    {
        foreach (var mission in announced.Keys.Where(done)) announced.TryRemove(mission, out _);
    }

    /// <summary>Everything worked out so far is dropped (the database was filled again).</summary>
    public void Clear()
    {
        previews.Clear();
        announced.Clear();
    }
}

/// <summary>The next trips of one floor as last chosen. Source null: no robot could be given a trip, so nobody was asked.</summary>
public sealed record DispatchPreview(string Floor, DateTime At)
{
    public DispatchPlanSource? Source { get; init; }
    public IReadOnlyList<NextTrip> Trips { get; init; } = [];
    public IReadOnlyDictionary<Guid, NextWait> Waiting { get; init; } = new Dictionary<Guid, NextWait>();
    /// <summary>When each robot of the floor can leave; a robot that cannot work is not in it.</summary>
    public IReadOnlyDictionary<Guid, DateTime> AvailableAt { get; init; } = new Dictionary<Guid, DateTime>();
    /// <summary>The missions that were looked at.</summary>
    public IReadOnlySet<Guid> Known { get; init; } = new HashSet<Guid>();
    public PlanComparedWithFirstCome? Compared { get; init; }
    /// <summary>When to look again although nothing happened; null: only when something happens.</summary>
    public DateTime? CheckAt { get; init; }

    /// <summary>What people see of it: the same text means there is nothing new to show.</summary>
    public string Shown => string.Join('|', [Source?.ToString() ?? "-",
        .. Trips.Select(trip => $"{trip.RobotCode}:{(trip.Ready ? trip.LeaveAt.ToString("HHmmss") : trip.LeaveAt.ToString("HHmm"))}:{string.Join(',', trip.Missions.Select(mission => $"{mission.Code}@{mission.Eta:HHmm}"))}"),
        .. Waiting.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}@{pair.Value.Eta:HHmm}{pair.Value.Reason}"),
        .. AvailableAt.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}~{(pair.Value <= At ? "now" : pair.Value.ToString("HHmm"))}")]);
}

/// <summary>Ready: the robot is free and leaves at LeaveAt. Otherwise it is still on its way home or charges, and LeaveAt is an estimate.</summary>
public sealed record NextTrip(Guid RobotId, string RobotCode, bool Ready, DateTime LeaveAt, double DistanceM, DateTime Back, IReadOnlyList<NextMission> Missions);

/// <summary>Late: whole minutes after the appointment; null when it is in time.</summary>
public sealed record NextMission(Guid Id, string Code, DateTime Eta, int? Late, string? LateReason);

public enum WaitReason
{
    /// <summary>No robot of the type is free yet.</summary>
    Busy,
    /// <summary>Too early for its appointment.</summary>
    Appointment,
    /// <summary>It waits for the robot the Operator chose.</summary>
    Chosen,
    /// <summary>No robot of the type works on the floor now.</summary>
    NoRobot,
    /// <summary>The floor has no pickup point for it.</summary>
    NoPickup
}

public sealed record NextWait(DateTime Eta, Guid? RobotId, WaitReason Reason, int? Late, string? LateReason);

/// <summary>The choice against first come, first served, over the missions of the queue that may be delivered now: average seconds until the delivery,
/// weighted late minutes and late missions.</summary>
public sealed record PlanComparedWithFirstCome(int? AverageSec, int? FirstComeAverageSec, double Late, double FirstComeLate, int LateCount, int FirstComeLateCount);
