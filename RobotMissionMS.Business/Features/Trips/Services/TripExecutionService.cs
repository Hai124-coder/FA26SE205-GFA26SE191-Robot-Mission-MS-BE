using System.Data;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Trips.Services;

public sealed class TripExecutionService(RobotMissionDbContext db, ITripRealtimePublisher? realtime = null, IMissionRealtimePublisher? missionRealtime = null,
    IActivityRealtimePublisher? activityRealtime = null, IDispatchSignal? dispatch = null, IChargingSessionService? charging = null,
    IToastPublisher? toasts = null) : ITripExecutionService
{
    /// <summary>How long the robot waits at the pickup for the cargo to be taken back before it goes home anyway.</summary>
    public const int ReturnWaitSeconds = 60;

    public Task<TripExecutionResult> ApplyAsync(TripExecutionEvent input, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => ApplyOnceAsync(input, cancellationToken), cancellationToken);

    private async Task<TripExecutionResult> ApplyOnceAsync(TripExecutionEvent input, CancellationToken cancellationToken)
    {
        if (input.TripId == Guid.Empty || input.RobotId == Guid.Empty || input.OccurredAt == default) return TripExecutionResult.Failure(TripExecutionError.InvalidEvent);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, cancellationToken) : null;
        await db.LockRobotAsync(input.RobotId, cancellationToken);
        var trip = await db.Trips.FromSqlInterpolated($"SELECT * FROM public.\"Trips\" WHERE \"Id\" = {input.TripId} FOR UPDATE")
            .Include(value => value.Zone).Include(value => value.Robot).Include(value => value.TripStops).ThenInclude(value => value.Location)
            .Include(value => value.Missions).ThenInclude(value => value.ToLocation).Include(value => value.Missions).ThenInclude(value => value.MissionType)
            .AsSplitQuery().SingleOrDefaultAsync(cancellationToken);
        if (trip is null) return TripExecutionResult.Failure(TripExecutionError.TripNotFound);
        if (trip.RobotId != input.RobotId) return TripExecutionResult.Failure(TripExecutionError.RobotMismatch);
        var at = input.OccurredAt.UtcDateTime;
        var previousTripStatus = trip.Status;
        var arrivedBefore = FindStop(trip, input.StopSequence)?.ArrivedAt is not null;
        var onboard = trip.Missions.Where(value => value.OnboardSince is not null).ToList();
        var result = input.Type switch
        {
            TripExecutionEventType.Started => Start(trip, at),
            TripExecutionEventType.Arrived => Arrive(trip, input.StopSequence, at),
            TripExecutionEventType.PickupCompleted => Pickup(trip, input.StopSequence, at),
            TripExecutionEventType.CompartmentEmpty => Empty(trip, input.MissionId, at),
            TripExecutionEventType.DeliveryFailed => Fail(trip, input.MissionId, at),
            TripExecutionEventType.StopCompleted => StopCompleted(trip, input.StopSequence, at),
            TripExecutionEventType.Completed => Complete(trip, at),
            TripExecutionEventType.ReturnSkipped => SkipReturn(trip, input.StopSequence),
            _ => TripExecutionResult.Failure(TripExecutionError.InvalidEvent)
        };
        if (!result.IsSuccess) return result;
        if (input.Type == TripExecutionEventType.StopCompleted) await AddReturnStopAsync(trip, at, cancellationToken);
        if (previousTripStatus != TripStatus.Completed && trip.Status == TripStatus.Completed)
            await db.SetRobotStateAfterWorkAsync(trip.Robot, cancellationToken, finishingTripId: trip.Id);
        var stateChanged = db.ChangeTracker.HasChanges();
        var missionUpdates = db.ChangeTracker.Entries<Mission>()
            .Where(entry => entry.Property(value => value.Status).IsModified)
            .Select(entry => new MissionRealtimeUpdate(entry.Entity.Id, DatabaseName(entry.Entity.Status), trip.RobotId, entry.Entity.SlotNo, MissionReason(input.Type)))
            .ToList();
        var events = stateChanged ? TripEvents.Describe(input, trip, at, arrivedBefore, onboard, await db.LateAfterSecondsAsync(cancellationToken)).ToList() : [];
        if (stateChanged)
        {
            AddActivity(input, trip, at);
            db.ActivityLogs.AddRange(events);
        }
        await db.SaveChangesAsync(cancellationToken);
        // Back at the station below 95 % the robot charges at once: CHARGING in the same transaction, so nothing is planned for it meanwhile.
        if (previousTripStatus != TripStatus.Completed && trip.Status == TripStatus.Completed && input.ReportedStatus == "CHARGING" && charging is not null)
            await charging.StartBySelfAsync(trip.RobotId, at, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        if (stateChanged && transaction is not null && realtime is not null)
            await realtime.PublishUpdatedAsync(trip.Zone.Code, ToRealtimeUpdate(trip), cancellationToken);
        if (transaction is not null && missionRealtime is not null)
            foreach (var update in missionUpdates) await missionRealtime.PublishTaskUpdatedAsync(trip.Zone.Code, update, cancellationToken);
        var activity = Activity(input, trip, at);
        if (stateChanged && transaction is not null && activityRealtime is not null)
            await activityRealtime.PublishAsync(trip.Zone.Code, activity ?? new ActivityRealtimeEvent(at, $"TRIP_{DatabaseName(input.Type)}", $"Trip:{trip.Id:D}", null), cancellationToken);
        if (transaction is not null && toasts is not null && events.Any(log => log.Action == TripEvents.StopsCompleted))
            await toasts.ToastAsync(trip.Zone.Code, TripEvents.Finished(trip), screen: "SC-17", cancellationToken: cancellationToken);
        // Nothing left to deliver: the next trip is chosen while the robot drives home. Back home it may leave again.
        if (stateChanged && (trip.Status == TripStatus.Completed || trip.TripStops.All(IsPassed))) dispatch?.Wake(trip.Zone.Code);
        return result;
    }

    private static TripExecutionResult Start(Trip trip, DateTime at)
    {
        if (trip.Status == TripStatus.InProgress) return TripExecutionResult.Success();
        if (trip.Status != TripStatus.Dispatched) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        trip.Status = TripStatus.InProgress; trip.StartedAt ??= at;
        // A route trip (waste, cleaning) has no pickup: its mission runs from the start.
        foreach (var mission in RouteMissions(trip).Where(value => value.Status == MissionStatus.Assigned))
        {
            mission.Status = MissionStatus.InProgress; mission.StartedAt ??= at;
            AddHistory(mission, MissionStatus.Assigned, at, "ROBOT_ROUTE_STARTED");
        }
        return TripExecutionResult.Success();
    }

    private static TripExecutionResult Arrive(Trip trip, int? sequence, DateTime at)
    {
        var start = Start(trip, at); if (!start.IsSuccess) return start;
        var stop = FindStop(trip, sequence); if (stop is null) return TripExecutionResult.Failure(TripExecutionError.StopNotFound);
        // A department left without a mission (GO_PARTIAL) is still on the robot's route: passing it changes nothing.
        if (stop.Status == TripStopStatus.Skipped) return TripExecutionResult.Success();
        if (trip.TripStops.Any(value => value.Seq < stop.Seq && !IsPassed(value))) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        if (stop.Status == TripStopStatus.Done) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        stop.Status = TripStopStatus.Arrived; stop.ArrivedAt ??= at;
        return TripExecutionResult.Success();
    }

    private static TripExecutionResult Pickup(Trip trip, int? sequence, DateTime at)
    {
        var arrived = Arrive(trip, sequence, at); if (!arrived.IsSuccess) return arrived;
        var stop = FindStop(trip, sequence)!;
        if (stop.Action != TripStopAction.Pickup) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        foreach (var mission in trip.Missions.Where(value => value.Status == MissionStatus.Assigned))
        {
            var previous = mission.Status; mission.Status = MissionStatus.InProgress; mission.PickedUpAt ??= at; mission.StartedAt ??= at; mission.OnboardSince = at;
            AddHistory(mission, previous, at, "ROBOT_PICKUP_COMPLETED");
        }
        return TripExecutionResult.Success();
    }

    private static TripExecutionResult Empty(Trip trip, Guid? missionId, DateTime at)
    {
        if (missionId is not { } id) return TripExecutionResult.Failure(TripExecutionError.InvalidEvent);
        var mission = trip.Missions.SingleOrDefault(value => value.Id == id); if (mission is null) return TripExecutionResult.Failure(TripExecutionError.MissionNotFound);
        if (mission.Status == MissionStatus.Completed) return TripExecutionResult.Success();
        if (mission.Status != MissionStatus.InProgress) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        if (mission.ToLocationId is null || !trip.TripStops.Any(value => value.LocationId == mission.ToLocationId && value.Action == TripStopAction.Drop && value.Status == TripStopStatus.Arrived))
            return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        var previous = mission.Status; mission.Status = MissionStatus.Completed; mission.CompletedAt ??= at; mission.OnboardSince = null;
        AddHistory(mission, previous, at, "ROBOT_COMPARTMENT_EMPTY");
        return TripExecutionResult.Success();
    }

    private static TripExecutionResult Fail(Trip trip, Guid? missionId, DateTime at)
    {
        var mission = trip.Missions.SingleOrDefault(value => value.Id == missionId); if (mission is null) return TripExecutionResult.Failure(TripExecutionError.MissionNotFound);
        if (mission.Status == MissionStatus.DeliveryFailed) return TripExecutionResult.Success();
        if (mission.Status is not (MissionStatus.Assigned or MissionStatus.InProgress)) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        var previous = mission.Status; mission.Status = MissionStatus.DeliveryFailed; mission.FailCount++;
        mission.FailReason = previous == MissionStatus.Assigned ? MissionFailReason.Other : MissionFailReason.NoRecipient;
        mission.FailNote = previous == MissionStatus.Assigned ? "Điểm lấy không xếp đủ hàng" : TripEvents.NoRecipient(trip, mission, at);
        AddHistory(mission, previous, at, "ROBOT_DELIVERY_FAILED");
        return TripExecutionResult.Success();
    }

    /// <summary>The robot has nothing left to do for this mission on the trip.</summary>
    private static bool IsFinished(Mission mission) => mission.Status is MissionStatus.Completed or MissionStatus.DeliveryFailed
        or MissionStatus.CompletedByHuman or MissionStatus.Cancelled;

    private static TripExecutionResult StopCompleted(Trip trip, int? sequence, DateTime at)
    {
        var stop = FindStop(trip, sequence); if (stop is null) return TripExecutionResult.Failure(TripExecutionError.StopNotFound);
        if (IsPassed(stop)) return TripExecutionResult.Success();
        if (stop.Status != TripStopStatus.Arrived) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        if (stop.Action == TripStopAction.Pickup && trip.Missions.Any(value => value.Status == MissionStatus.Assigned)) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        if (stop.Action == TripStopAction.Drop && trip.Missions.Any(value => value.ToLocationId == stop.LocationId && !IsFinished(value))) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        stop.Status = TripStopStatus.Done; stop.DepartedAt ??= at;
        // A10: the cargo nobody took is handed back at the pickup.
        if (stop.Action == TripStopAction.Return)
            foreach (var mission in trip.Missions.Where(value => value.OnboardSince is not null)) { mission.OnboardSince = null; mission.ReturnedAt = at; }
        return TripExecutionResult.Success();
    }

    private static TripExecutionResult SkipReturn(Trip trip, int? sequence)
    {
        var stop = FindStop(trip, sequence); if (stop is null) return TripExecutionResult.Failure(TripExecutionError.StopNotFound);
        if (stop.Action != TripStopAction.Return) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        if (stop.Status is TripStopStatus.Pending or TripStopStatus.Arrived) stop.Status = TripStopStatus.Skipped;
        return TripExecutionResult.Success();
    }

    /// <summary>
    /// stopDone() of engine.js: after the last department, cargo still on the robot goes back to the pickup. The stop is added to the trip
    /// and sent to the robot as the RETURN command with addStop.
    /// </summary>
    private async Task AddReturnStopAsync(Trip trip, DateTime at, CancellationToken ct)
    {
        if (trip.Kind is not (TripKind.Delivery or TripKind.Reassign) || trip.TripStops.Any(value => value.Action == TripStopAction.Return)
            || trip.TripStops.Any(value => value.Action == TripStopAction.Drop && !IsPassed(value))) return;
        var back = trip.Missions.Where(value => value.OnboardSince is not null).OrderBy(value => value.SlotNo).ToList();
        var pickup = trip.TripStops.OrderBy(value => value.Seq).FirstOrDefault(value => value.Action == TripStopAction.Pickup);
        if (back.Count == 0 || pickup is null) return;
        var last = trip.TripStops.OrderBy(value => value.Seq).Last().Location.MapNodeCode;
        var routes = await MapRoutes.LoadAsync(db, trip.MapVersionId, ct);
        var home = await db.ChargingStations.AsNoTracking().Where(value => value.Id == trip.Robot.HomeChargingStationId).Select(value => value.Location.MapNodeCode).SingleOrDefaultAsync(ct);
        var stop = new TripStop
        {
            Id = Guid.NewGuid(), TripId = trip.Id, Seq = trip.TripStops.Max(value => value.Seq) + 1, LocationId = pickup.LocationId, Location = pickup.Location,
            Action = TripStopAction.Return, Status = TripStopStatus.Pending
        };
        trip.TripStops.Add(stop);
        db.TripStops.Add(stop);
        // On the command topic: its commandId keeps a repeated delivery from adding the stop twice.
        var command = new Dictionary<string, object>
        {
            ["orderId"] = trip.TripCode,
            ["addStop"] = new { seq = stop.Seq, nodeId = pickup.Location.MapNodeCode, action = "RETURN", taskIds = back.Select(value => value.MissionCode).ToList(), timeoutSec = ReturnWaitSeconds }
        };
        // Without a way (a locked edge) the command goes without path and the robot finds its own way.
        if (RobotPaths.Build(routes, last, [(stop.Seq, pickup.Location.MapNodeCode)], home) is { } leg)
            (command["path"], command["returnPath"]) = (leg.Path, leg.ReturnPath);
        db.RobotCommandOutbox.Add(RobotCommands.Create(trip.Robot, "RETURN", at, command));
        db.ActivityLogs.Add(new ActivityLog
        {
            Timestamp = at, Action = "TRIP_RETURN_ADDED", TargetObject = $"Trip:{trip.Id:D}", ZoneId = trip.ZoneId, EventKind = "info",
            DisplayText = $"{trip.Robot.RobotCode} mang {back.Count} ngăn chưa giao được về {pickup.Location.Name}"
        });
    }

    private static TripExecutionResult Complete(Trip trip, DateTime at)
    {
        if (trip.Status == TripStatus.Completed) return TripExecutionResult.Success();
        if (trip.Status != TripStatus.InProgress) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        if (!trip.TripStops.All(IsPassed)) return TripExecutionResult.Failure(TripExecutionError.InvalidTransition);
        foreach (var mission in RouteMissions(trip).Where(value => value.Status == MissionStatus.InProgress))
        {
            mission.Status = MissionStatus.Completed; mission.CompletedAt ??= at;
            AddHistory(mission, MissionStatus.InProgress, at, "ROBOT_ROUTE_COMPLETED");
        }
        if (trip.Missions.Any(value => !IsFinished(value))) return TripExecutionResult.Failure(TripExecutionError.MissionNotCompleted);
        trip.Status = TripStatus.Completed; trip.CompletedAt ??= at;
        // The RETURN stop was skipped: cargo nobody took leaves the robot at its station, where the trip ends.
        foreach (var mission in trip.Missions.Where(value => value.OnboardSince is not null)) { mission.OnboardSince = null; mission.ReturnedAt = at; }
        return TripExecutionResult.Success();
    }

    private static bool IsPassed(TripStop stop) => stop.Status is TripStopStatus.Done or TripStopStatus.Skipped;
    private static IEnumerable<Mission> RouteMissions(Trip trip) => trip.Kind is TripKind.Waste or TripKind.Clean ? trip.Missions : [];
    private static TripStop? FindStop(Trip trip, int? sequence) => sequence is null ? null : trip.TripStops.SingleOrDefault(value => value.Seq == sequence.Value);
    private static string? MissionReason(TripExecutionEventType type) => type switch
    {
        TripExecutionEventType.PickupCompleted => "ROBOT_PICKUP_COMPLETED",
        TripExecutionEventType.CompartmentEmpty => "ROBOT_COMPARTMENT_EMPTY",
        TripExecutionEventType.DeliveryFailed => "ROBOT_DELIVERY_FAILED",
        _ => null
    };
    private static TripRealtimeUpdate ToRealtimeUpdate(Trip trip) => new(
        trip.Id,
        trip.TripStops.OrderBy(value => value.Seq).FirstOrDefault(value => value.Status != TripStopStatus.Done)?.Seq,
        trip.TripStops.OrderBy(value => value.Seq).Select(value => new TripRealtimeStop(value.Seq, DatabaseName(value.Action), DatabaseName(value.Status))).ToList(),
        trip.Missions.OrderBy(value => value.SlotNo).Select(value => new TripRealtimeSlot(value.Id, value.SlotNo, DatabaseName(value.Status))).ToList());
    private static string DatabaseName<T>(T value) where T : struct, Enum => System.Text.Json.JsonNamingPolicy.SnakeCaseUpper.ConvertName(value.ToString());
    private void AddActivity(TripExecutionEvent input, Trip trip, DateTime at)
    {
        var item = Activity(input, trip, at); var entry = item is null ? null : new ActivityLog { Timestamp = item.Timestamp, Action = item.Action, TargetObject = item.TargetObject, ZoneId = trip.ZoneId };
        if (entry is not null) db.ActivityLogs.Add(entry);
    }
    private static ActivityRealtimeEvent? Activity(TripExecutionEvent input, Trip trip, DateTime at) => input.Type switch
    {
        TripExecutionEventType.Started => new(at, "TRIP_STARTED", $"Trip:{trip.Id:D}", null),
        TripExecutionEventType.StopCompleted => new(at, "TRIP_STOP_COMPLETED", $"Trip:{trip.Id:D}", null),
        TripExecutionEventType.CompartmentEmpty when input.MissionId is { } missionId => new(at, "MISSION_COMPLETED", $"Mission:{missionId:D}", null),
        TripExecutionEventType.Completed => new(at, "TRIP_COMPLETED", $"Trip:{trip.Id:D}", null), _ => null
    };
    private static void AddHistory(Mission mission, MissionStatus from, DateTime at, string reason) => mission.MissionStatusHistories.Add(new MissionStatusHistory { Id = Guid.NewGuid(), MissionId = mission.Id, FromStatus = from, ToStatus = mission.Status, ChangedAt = at, Reason = reason });
}
