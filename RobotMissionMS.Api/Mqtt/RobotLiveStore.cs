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
    }

    public DateTime Now => clock.GetUtcNow().UtcDateTime;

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
            entry.State = state;
            derived = Derive(previous, state);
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
        if (state.IsSynced && state.Status is "IDLE" or "CHARGING" && previous?.Status is null or "RETURNING")
            events.Add(new RobotEventMessage(state.RobotId, state.Timestamp, "RETURNED", previous?.OrderId));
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
            entry.RobotRowStatus = state.Status;
            entry.RobotRowAt = Now;
            entry.RobotRowValues = (state.X, state.Y, state.Battery);
            if (!item.WriteTelemetry) return;
            entry.PersistedStatus = state.Status;
            entry.TelemetryRowAt = Now;
        }
    }

    private static RobotLiveView View(Entry entry) => new(entry.Robot, entry.State, entry.IsConnected, entry.LastSeenAt);
}

public sealed record RobotLiveView(RobotListItemResponse Robot, RobotStateMessage? State, bool IsConnected, DateTime LastSeenAt);
public sealed record RobotPersistItem(Guid RobotId, string RobotCode, bool IsConnected, DateTime ReceivedAt, RobotStateMessage? State, bool WriteTelemetry);
