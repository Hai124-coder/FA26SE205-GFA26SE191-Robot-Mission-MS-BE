using System.Collections.Concurrent;
using RobotMissionMS.Business.Features.Robots.DTOs;

namespace RobotMissionMS.Api.Mqtt;

public enum RobotStateAcceptance { Accepted, Stale, UnknownRobot }

/// <summary>
/// Latest state of every robot, kept in memory. Heartbeats use the time a message was received.
/// Nothing here waits for the database: rows are written later by RobotStatePersistenceWorker.
/// </summary>
public sealed class RobotLiveStore(TimeProvider? timeProvider = null)
{
    /// <summary>At most one telemetry row per robot in this window (docs/06 decision 25).</summary>
    public static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InitRetry = TimeSpan.FromSeconds(5);

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Entry> robots = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object broker = new();
    private DateTime? brokerLostAt;
    private DateTime brokerBackAt;
    private bool brokerReported;

    private sealed class Entry
    {
        public required RobotListItemResponse Robot;
        public required bool IsConnected;
        public required DateTime LastSeenAt;
        public RobotStateMessage? State;
        public bool PersistedConnected;
        public string? PersistedStatus;      // status of the last telemetry row
        public DateTime? TelemetryRowAt;
        public string? RobotRowStatus;       // status at the last update of the Robots row
        public DateTime RobotRowAt;
        public (double X, double Y, int Battery)? RobotRowValues;
        public DateTime InitSentAt;
        public bool Seen;                    // reported since the backend started
        public bool DisconnectReported;      // DISCONNECTED raised (or covered by BROKER_DOWN) for this silence
        public (string Trip, DateTime Since)? FreeOnTrip;   // free at its station while the database has it on this trip
        public (RobotStateMessage State, DateTime At)? UnwrittenCharging;
        public bool ChargedSinceWrite;      // CHARGING reported after the last write of another status: IDLE then means the charge ended // CHARGING seen between two writes, so a short charge still starts its session
    }

    public DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Ends when the robots were read for the first time: until then a message belongs to nobody and would be lost.</summary>
    public Task Loaded => loaded.Task;

    /// <summary>Takes over the business data (state, trip, home, slots) read from the database.</summary>
    public void SetRobots(IReadOnlyList<RobotListItemResponse> items)
    {
        foreach (var item in items)
        {
            // A robot the database believes online gets one heartbeat window to report after a restart.
            var entry = robots.GetOrAdd(item.RobotCode, _ => new Entry
            {
                Robot = item, IsConnected = item.IsConnected, PersistedConnected = item.IsConnected, LastSeenAt = Now
            });
            lock (entry) entry.Robot = item;
        }
        foreach (var code in robots.Keys.Except(items.Select(item => item.RobotCode)).ToList())
            robots.TryRemove(code, out _);
        loaded.TrySetResult();
    }

    /// <summary>Takes over the business data of one robot right after a change, without waiting for the next catalog read.</summary>
    public RobotLiveView? Update(RobotListItemResponse item)
    {
        if (!robots.TryGetValue(item.RobotCode, out var entry)) return null;
        lock (entry)
        {
            entry.Robot = item;
            return View(entry);
        }
    }

    public RobotStateAcceptance Accept(RobotStateMessage state, out RobotLiveView? view, out List<RobotEventMessage> derived)
    {
        view = null;
        derived = [];
        if (!robots.TryGetValue(state.RobotId, out var entry)) return RobotStateAcceptance.UnknownRobot;
        lock (entry)
        {
            var previous = entry.State;
            // Late or reordered message of a robot that is already reporting. A clock that jumped back is accepted once the robot was silent.
            if (previous is not null && entry.IsConnected && state.Timestamp < previous.Timestamp)
                return RobotStateAcceptance.Stale;

            var reconnected = !entry.IsConnected;
            entry.LastSeenAt = Now;
            entry.IsConnected = true;
            entry.Seen = true;
            entry.DisconnectReported = false;
            entry.State = state;
            if (state is { IsSynced: true, Status: "CHARGING" } && entry.RobotRowStatus != "CHARGING") entry.UnwrittenCharging ??= (state, entry.LastSeenAt);
            if (state is { IsSynced: true, Status: "CHARGING" }) entry.ChargedSinceWrite = true;
            derived = Derive(previous, state);
            // A robot that restarted lost its order (contracts/mqtt.md 2c rule 6): one RESTARTED while the database still holds its trip.
            if (!state.IsSynced && previous is not { IsSynced: false } && entry.Robot.ActiveTripCode is { } tripCode)
                derived.Add(new RobotEventMessage(state.RobotId, state.Timestamp, "RESTARTED", tripCode));
            if (reconnected) derived.Add(new RobotEventMessage(state.RobotId, state.Timestamp, "RECONNECTED", state.OrderId));
            view = View(entry);
            return RobotStateAcceptance.Accepted;
        }
    }

    private static List<RobotEventMessage> Derive(RobotStateMessage? previous, RobotStateMessage state)
    {
        var events = new List<RobotEventMessage>();
        if (state.Status == "MOVING" && state.OrderId is not null && (previous?.OrderId != state.OrderId || previous.Status is "IDLE" or "CHARGING"))
            events.Add(new RobotEventMessage(state.RobotId, state.Timestamp, "STARTED", state.OrderId));
        var sameStop = previous?.Status == "AT_STOP" && previous.OrderId == state.OrderId && previous.AtStopSeq == state.AtStopSeq;
        if (state.Status == "AT_STOP" && state.AtStopSeq is not null && state.OrderId is not null && !sameStop)
            events.Add(new RobotEventMessage(state.RobotId, state.Timestamp, "ARRIVED", state.OrderId, state.AtStopSeq));
        // Free again: the trip is over. Not only after RETURNING: a robot that was offline on its way is first heard of again at its station.
        if (state.IsSynced && state.Status is "IDLE" or "CHARGING" && previous?.Status is not ("IDLE" or "CHARGING"))
            events.Add(new RobotEventMessage(state.RobotId, state.Timestamp, "RETURNED", previous?.OrderId, Status: state.Status));
        // BATTERY_CRITICAL comes as an event of its own; OPERATOR_STOP is the STOP of the backend.
        if (state.Status == "ERROR" && state.Error is { } error && error is not ("OPERATOR_STOP" or "BATTERY_CRITICAL")
            && (previous?.Status != "ERROR" || previous.Error != error))
            events.Add(new RobotEventMessage(state.RobotId, state.Timestamp, "FAULTED", state.OrderId, Error: error));
        return events;
    }

    /// <summary>The broker reported the last will of this robot. Null when it was already offline.</summary>
    public RobotLiveView? MarkOffline(string robotCode)
    {
        if (!robots.TryGetValue(robotCode, out var entry)) return null;
        lock (entry)
        {
            if (!entry.IsConnected) return null;
            entry.IsConnected = false;
            return View(entry);
        }
    }

    public IReadOnlyList<RobotLiveView> MarkStaleOffline(TimeSpan timeout)
    {
        var changed = new List<RobotLiveView>();
        foreach (var entry in robots.Values)
            lock (entry)
            {
                if (!entry.IsConnected || Now - entry.LastSeenAt <= timeout) continue;
                entry.IsConnected = false;
                changed.Add(View(entry));
            }
        return changed;
    }

    /// <summary>B5: robots silent for longer than the timeout, once per silence. A robot not heard since the backend started is left out.</summary>
    public IReadOnlyList<RobotLiveView> TakeDisconnected(TimeSpan timeout)
    {
        var due = new List<RobotLiveView>();
        DateTime back;
        lock (broker)
        {
            if (brokerLostAt is not null) return due;
            back = brokerBackAt;
        }
        foreach (var entry in robots.Values)
            lock (entry)
            {
                // After the backend's own link to the broker came back, robots get a full window to report again.
                var silentSince = entry.LastSeenAt > back ? entry.LastSeenAt : back;
                if (!entry.Seen || entry.IsConnected || entry.DisconnectReported || Now - silentSince <= timeout) continue;
                entry.DisconnectReported = true;
                due.Add(View(entry));
            }
        return due;
    }

    /// <summary>
    /// STALLED: robots that report to be free (no order) while the database still has them on a trip, for longer than this time: a message
    /// got lost on the way. Repeated after the same time while it lasts.
    /// </summary>
    public IReadOnlyList<RobotEventMessage> TakeStalled(TimeSpan after)
    {
        var stalled = new List<RobotEventMessage>();
        foreach (var entry in robots.Values)
            lock (entry)
            {
                var free = entry is { IsConnected: true, State: { IsSynced: true, OrderId: null, Status: "IDLE" or "CHARGING" }, Robot.State: "ON_TRIP" };
                if (!free || entry.Robot.ActiveTripCode is not { } trip) { entry.FreeOnTrip = null; continue; }
                if (entry.FreeOnTrip is not { } since || since.Trip != trip) { entry.FreeOnTrip = (trip, Now); continue; }
                if (Now - since.Since < after) continue;
                entry.FreeOnTrip = (trip, Now);
                stalled.Add(new RobotEventMessage(entry.Robot.RobotCode, clock.GetUtcNow(), "STALLED", trip, Status: entry.State!.Status));
            }
        return stalled;
    }

    /// <summary>The incident could not be written: the silence is reported again on the next check.</summary>
    public void Unreport(string robotCode)
    {
        if (!robots.TryGetValue(robotCode, out var entry)) return;
        lock (entry) entry.DisconnectReported = false;
    }

    public bool IsBrokerLost { get { lock (broker) return brokerLostAt is not null; } }

    public void BrokerLost() { lock (broker) brokerLostAt ??= Now; }

    public void BrokerBack()
    {
        lock (broker)
        {
            if (brokerLostAt is null) return;
            (brokerLostAt, brokerReported, brokerBackAt) = (null, false, Now);
        }
    }

    /// <summary>
    /// brokerDown() of engine.js: true once when the broker has been gone longer than the timeout. Every robot is offline from then and
    /// counted as reported, so no DISCONNECTED is raised for each of them. changed: robots that were still shown online.
    /// </summary>
    public bool TakeBrokerDown(TimeSpan timeout, out IReadOnlyList<RobotLiveView> changed)
    {
        var list = new List<RobotLiveView>();
        changed = list;
        lock (broker)
        {
            if (brokerLostAt is not { } lost || brokerReported || Now - lost <= timeout) return false;
            brokerReported = true;
        }
        foreach (var entry in robots.Values)
            lock (entry)
            {
                entry.DisconnectReported = true;
                if (!entry.IsConnected) continue;
                entry.IsConnected = false;
                list.Add(View(entry));
            }
        return true;
    }

    /// <summary>Lets the broker check be undone when its incident could not be written.</summary>
    public void UnreportBroker() { lock (broker) brokerReported = false; }

    public RobotLiveView? Find(string robotCode)
    {
        if (!robots.TryGetValue(robotCode, out var entry)) return null;
        lock (entry) return View(entry);
    }

    /// <summary>INIT is due while the robot reports synced=false, repeated every 5 seconds until it answers.</summary>
    public RobotListItemResponse? TakeInit(string robotCode)
    {
        if (!robots.TryGetValue(robotCode, out var entry)) return null;
        lock (entry)
        {
            if (entry.State is not { IsSynced: false } || Now - entry.InitSentAt < InitRetry) return null;
            entry.InitSentAt = Now;
            return entry.Robot;
        }
    }

    public IReadOnlyList<RobotPersistItem> TakeDue()
    {
        var due = new List<RobotPersistItem>();
        var now = Now;
        foreach (var entry in robots.Values)
            lock (entry)
            {
                var connectionChanged = entry.IsConnected != entry.PersistedConnected;
                var state = entry.State;
                var usable = state is { IsSynced: true } && entry.IsConnected;
                var telemetry = usable && state!.Status != entry.PersistedStatus
                    && (entry.TelemetryRowAt is not { } rowAt || now - rowAt >= PersistInterval);
                var snapshot = usable && (state!.Status != entry.RobotRowStatus
                    || now - entry.RobotRowAt >= PersistInterval && entry.RobotRowValues != (state.X, state.Y, state.Battery));
                if (usable && entry.UnwrittenCharging is { } charging && state!.Status != "CHARGING")
                    due.Add(new RobotPersistItem(entry.Robot.Id, entry.Robot.RobotCode, entry.IsConnected, charging.At, charging.State, false));
                if (connectionChanged || telemetry || snapshot)
                    due.Add(new RobotPersistItem(entry.Robot.Id, entry.Robot.RobotCode, entry.IsConnected, entry.LastSeenAt, state, telemetry));
            }
        return due;
    }

    /// <summary>Called after the commit, so a failed write is simply due again.</summary>
    public void MarkPersisted(RobotPersistItem item)
    {
        if (!robots.TryGetValue(item.RobotCode, out var entry)) return;
        lock (entry)
        {
            entry.PersistedConnected = item.IsConnected;
            if (item.State is not { IsSynced: true } state) return;
            if (state.Status == "CHARGING") entry.UnwrittenCharging = null;
            else entry.ChargedSinceWrite = false;
            entry.RobotRowStatus = state.Status;
            entry.RobotRowAt = Now;
            entry.RobotRowValues = (state.X, state.Y, state.Battery);
            if (!item.WriteTelemetry) return;
            entry.PersistedStatus = state.Status;
            entry.TelemetryRowAt = Now;
        }
    }

    private static RobotLiveView View(Entry entry) => new(entry.Robot, entry.State, entry.IsConnected, entry.LastSeenAt, entry.ChargedSinceWrite);
}

public sealed record RobotLiveView(RobotListItemResponse Robot, RobotStateMessage? State, bool IsConnected, DateTime LastSeenAt, bool Charged = false);
public sealed record RobotPersistItem(Guid RobotId, string RobotCode, bool IsConnected, DateTime ReceivedAt, RobotStateMessage? State, bool WriteTelemetry);
