using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

public sealed class DispatchService(RobotMissionDbContext db, DispatchBoard board, TimeProvider? timeProvider = null, IAiScheduler? ai = null, IAiDownReporter? aiDown = null,
    IPlanRealtimePublisher? boardRealtime = null, IMissionRealtimePublisher? missionRealtime = null, ITripRealtimePublisher? tripRealtime = null,
    IActivityRealtimePublisher? activityRealtime = null, IToastPublisher? toasts = null) : IDispatchService
{
    /// <summary>After robots left, the rest is chosen again at once. More rounds than this are left to the next look.</summary>
    private const int MaxRounds = 4;
    /// <summary>While orders wait, the floor is looked at again at least this often: times move on and appointments come closer.</summary>
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(15);
    /// <summary>A floor without waiting orders is looked at seldom; an order wakes it.</summary>
    private static readonly TimeSpan LookAtEmpty = TimeSpan.FromMinutes(1);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<DispatchPreview> RunAsync(string floor, CancellationToken cancellationToken = default)
    {
        floor = floor.Trim();
        var gate = board.Gate(floor);
        await gate.WaitAsync(cancellationToken);
        try
        {
            for (var round = 1; ; round++)
            {
                var (preview, paused) = await ChooseAsync(floor, cancellationToken);
                var changed = false;
                if (!paused && round < MaxRounds)
                    foreach (var trip in preview.Trips.Where(trip => trip.Ready && trip.LeaveAt <= clock.GetUtcNow().UtcDateTime))
                        // Null: it left. Otherwise something changed since the choice, which is then made again.
                        changed |= await LeaveAsync(null, floor, trip, preview, cancellationToken) is null or DispatchError.TripChanged or DispatchError.RobotNotReady;
                if (changed) continue;
                if (board.Set(preview) && boardRealtime is not null) await boardRealtime.PublishDraftedAsync(floor, cancellationToken);
                await AnnounceLateAsync(floor, preview, cancellationToken);
                return preview;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<DispatchError?> SetPausedAsync(Guid userId, string floor, bool paused, CancellationToken cancellationToken = default)
    {
        floor = floor.Trim();
        var log = await db.RetryOnConflictAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, cancellationToken);
            var zone = await LockZoneAsync(floor, cancellationToken);
            if (zone is null || zone.DispatchPausedAt is not null == paused) return null;
            var now = clock.GetUtcNow().UtcDateTime;
            zone.DispatchPausedAt = paused ? now : null;
            zone.DispatchPausedByUserId = paused ? userId : null;
            var entry = new ActivityLog
            {
                UserId = userId, Timestamp = now, Action = paused ? "DISPATCH_PAUSED" : "DISPATCH_RESUMED", TargetObject = $"Zone:{zone.Id:D}", ZoneId = zone.Id,
                EventKind = paused ? "warn" : "ok",
                DisplayText = paused ? "Operator tạm dừng tự động: robot về trạm thì chờ Operator cho đi" : "Operator bật lại tự động: robot sẵn sàng thì tự đi"
            };
            db.ActivityLogs.Add(entry);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return entry;
        }, cancellationToken);
        if (log is null) return await db.Zones.AnyAsync(zone => zone.Code == floor, cancellationToken) ? null : DispatchError.FloorNotFound;
        board.Wake(floor);
        await PublishActivityAsync(floor, log, cancellationToken);
        if (boardRealtime is not null) await boardRealtime.PublishDraftedAsync(floor, cancellationToken);
        return null;
    }

    public async Task<DispatchError?> SendAsync(Guid userId, string floor, Guid robotId, IReadOnlyCollection<Guid> missionIds, CancellationToken cancellationToken = default)
    {
        floor = floor.Trim();
        // What the Operator sees is sent, nothing else: when the list changed meanwhile they read the new one first.
        if (board.Of(floor) is not { } preview || preview.Trips.FirstOrDefault(trip => trip.RobotId == robotId) is not { } trip
            || !trip.Missions.Select(mission => mission.Id).ToHashSet().SetEquals(missionIds)) return DispatchError.TripChanged;
        if (!trip.Ready) return DispatchError.RobotNotReady;
        var error = await LeaveAsync(userId, floor, trip, preview, cancellationToken);
        board.Wake(floor);
        return error;
    }

    public async Task<DispatchError?> ArrangeAsync(Guid userId, string floor, Guid missionId, Guid? robotId, bool hold, CancellationToken cancellationToken = default)
    {
        floor = floor.Trim();
        var (error, log) = await db.RetryOnConflictAsync(() => ArrangeOnceAsync(userId, floor, missionId, robotId, hold, cancellationToken), cancellationToken);
        if (error is not null) return error;
        board.Wake(floor);
        if (log is not null) await PublishActivityAsync(floor, log, cancellationToken);
        if (boardRealtime is not null) await boardRealtime.PublishDraftedAsync(floor, cancellationToken);
        return null;
    }

    private async Task<(DispatchError? Error, ActivityLog? Log)> ArrangeOnceAsync(Guid userId, string floor, Guid missionId, Guid? robotId, bool hold, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, ct);
        var zone = await LockZoneAsync(floor, ct);
        if (zone is null) return (DispatchError.FloorNotFound, null);
        var mission = await db.Missions.Include(value => value.MissionType).SingleOrDefaultAsync(value => value.Id == missionId && value.ZoneId == zone.Id, ct);
        if (mission is null) return (DispatchError.TaskNotFound, null);
        if (mission.Status is not (MissionStatus.Pending or MissionStatus.Rescheduled) || mission.TripId is not null) return (DispatchError.NotWaiting, null);
        var now = clock.GetUtcNow().UtcDateTime;
        Robot? robot = null;
        if (robotId is { } id)
        {
            robot = await db.Robots.AsNoTracking().Include(value => value.RobotType).SingleOrDefaultAsync(value => value.Id == id && value.ZoneId == zone.Id && value.DecommissionedAt == null, ct);
            if (robot is null) return (DispatchError.RobotNotOfFloor, null);
            if (robot.RobotTypeId != mission.MissionType.RobotTypeId) return (DispatchError.RobotTypeMismatch, null);
            var context = await PlanningContext.LoadAsync(db, zone, now, ct);
            if (context?.Robots.FirstOrDefault(value => value.Id == id)?.AvailableAt is null) return (DispatchError.RobotNotWorking, null);
            if (await db.Missions.CountAsync(value => value.PinnedRobotId == id && value.Id != missionId && value.TripId == null
                    && (value.Status == MissionStatus.Pending || value.Status == MissionStatus.Rescheduled), ct) >= robot.RobotType.Slots) return (DispatchError.RobotFull, null);
        }
        var held = hold && robot is null;
        if (mission.PinnedRobotId == robot?.Id && mission.HeldAt is not null == held) return (null, null);
        (mission.PinnedRobotId, mission.HeldAt) = (robot?.Id, held ? now : null);
        mission.Version++;
        var log = new ActivityLog
        {
            UserId = userId, Timestamp = now, Action = held ? "TASK_HELD" : robot is not null ? "TASK_ROBOT_CHOSEN" : "TASK_LEFT_TO_SYSTEM", TargetObject = $"Mission:{mission.Id:D}",
            ZoneId = zone.Id, EventKind = "info",
            DisplayText = held ? $"Operator giữ {mission.MissionCode} lại ở hàng chờ" : robot is not null ? $"Operator giao {mission.MissionCode} cho {robot.RobotCode}"
                : $"Operator để hệ thống chọn robot cho {mission.MissionCode}"
        };
        db.ActivityLogs.Add(log);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (null, log);
    }

    /// <summary>What would happen next. The AI is asked before any transaction is opened, so its answer holds no lock.</summary>
    private async Task<(DispatchPreview Preview, bool Paused)> ChooseAsync(string floor, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow().UtcDateTime;
        var zone = await db.Zones.AsNoTracking().SingleOrDefaultAsync(value => value.Code == floor, ct);
        var nothing = new DispatchPreview(floor, now) { CheckAt = now + LookAtEmpty };
        // A floor under maintenance sends no new trip: its map may still change. The missions stay in the queue.
        if (zone is not { IsActive: true, OperationMode: ZoneMode.Normal }) return (nothing, true);
        var context = await PlanningContext.LoadAsync(db, zone, now, ct);
        if (context?.Map is null) return (nothing, true);
        // Who could work is shown with an empty queue too.
        nothing = nothing with { AvailableAt = context.Robots.Where(robot => robot.AvailableAt is not null).ToDictionary(robot => robot.Id, robot => robot.AvailableAt!.Value) };
        if (context.Missions.Count == 0) return (nothing, true);

        var planner = context.Planner();
        var asked = context.Next.Count > 0 && context.Pending.Count > 0;
        var answer = asked ? await AskAiAsync(context, ct) : null;
        // The AI keeps its assignment and the stops get their best order; the fallback keeps its order.
        var evaluation = answer is not null ? planner.Evaluate(answer, fixedOrder: false) : planner.Evaluate(planner.Fallback(context.Next), fixedOrder: true);
        var ready = context.Ready.Select(robot => robot.Id).ToHashSet();
        var codes = context.Robots.ToDictionary(robot => robot.Id, robot => robot.Code);
        var trips = evaluation.Trips.Select(trip => new NextTrip(trip.RobotId, codes[trip.RobotId], ready.Contains(trip.RobotId), LeaveAt(trip), trip.DistanceM, trip.Back,
            trip.Missions.Select(mission => new NextMission(mission.Id, mission.Code, evaluation.Deliveries[mission.Id].Done, Late(mission.Id), Why(mission.Id))).ToList()))
            .OrderBy(trip => trip.LeaveAt).ThenBy(trip => trip.RobotCode, StringComparer.Ordinal).ToList();
        var pending = context.Pending.ToDictionary(mission => mission.Id);
        var preview = nothing with
        {
            Source = !asked ? null : answer is not null ? DispatchPlanSource.Ai : DispatchPlanSource.Fallback,
            Trips = trips,
            Waiting = evaluation.Waiting.ToDictionary(id => id, id => new NextWait(evaluation.Deliveries[id].Done, evaluation.Deliveries[id].ExpectedRobotId, Reason(pending[id]), Late(id), Why(id))),
            Known = context.Missions.Keys.ToHashSet(),
            Compared = asked ? planner.Compare(evaluation, context.Next) : null,
            CheckAt = trips.Where(trip => trip.LeaveAt > now).Select(trip => trip.LeaveAt).Append(now + LookAgain).Min()
        };
        return (preview, zone.DispatchPausedAt is not null);

        // A free robot waits a moment for more orders, so that the Operator can still correct the first one; an urgent order does not wait.
        DateTime LeaveAt(PlannedTrip trip) => trip.Missions.Any(mission => mission.Priority == MissionPriority.Urgent) ? trip.StartAt
            : Max(trip.StartAt, trip.Missions.Min(mission => mission.CreatedAt).AddSeconds(context.Settings.GatherSeconds));
        int? Late(Guid id) => evaluation.Reasons.GetValueOrDefault(id)?.LateMinutes;
        string? Why(Guid id) => evaluation.Reasons.GetValueOrDefault(id)?.Why;
        WaitReason Reason(PlannerMission mission) => mission.Pickup is null ? WaitReason.NoPickup
            : evaluation.Deliveries[mission.Id].ExpectedRobotId is null ? WaitReason.NoRobot
            : mission.Earliest is not null ? WaitReason.Appointment
            : mission.RobotId is not null ? WaitReason.Chosen : WaitReason.Busy;
    }

    /// <summary>Null when the AI is off, down, too slow or breaks a rule: the fallback chooses (BR-15).</summary>
    private async Task<Dictionary<Guid, List<PlannerMission>>?> AskAiAsync(PlanningContext context, CancellationToken ct)
    {
        if (ai is not { Enabled: true }) return null;
        var reply = await ai.PlanAsync(AiPlanning.Request(context), ct);
        var assign = reply is null ? null : AiPlanning.Assign(context, reply);
        if (aiDown is not null)
        {
            if (assign is null) await aiDown.ReportAsync(ct);
            else await aiDown.RecoveredAsync(ct);
        }
        return assign;
    }

    /// <summary>The robot leaves with exactly these missions. Everything is checked again on the locked floor.</summary>
    private async Task<DispatchError?> LeaveAsync(Guid? userId, string floor, NextTrip trip, DispatchPreview preview, CancellationToken ct)
    {
        // The robot is locked and sent in one transaction, so a second run after a lost connection cannot send it twice.
        var (error, publish) = await db.RunWithRetryAsync(() => LeaveOnceAsync(userId, floor, trip, preview, ct), ct);
        if (publish is not null) await publish();
        return error;
    }

    private async Task<(DispatchError? Error, Func<Task>? Publish)> LeaveOnceAsync(Guid? userId, string floor, NextTrip chosen, DispatchPreview preview, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, ct);
        var zone = await LockZoneAsync(floor, ct);
        if (zone is not { IsActive: true }) return (DispatchError.FloorNotFound, null);
        if (zone.OperationMode != ZoneMode.Normal) return (DispatchError.FloorMaintenance, null);
        if (userId is null && zone.DispatchPausedAt is not null) return (DispatchError.Paused, null);
        var robot = await db.LockRobotAsync(chosen.RobotId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var context = await PlanningContext.LoadAsync(db, zone, now, ct);
        if (context?.Map is null) return (DispatchError.NoRoute, null);
        var planned = context.Ready.FirstOrDefault(value => value.Id == chosen.RobotId);
        if (robot is null || planned is null || !PlanningContext.IsReady(robot, context.MinBattery)) return (DispatchError.RobotNotReady, null);
        // An urgent order that came in while the AI answered may belong on this robot.
        if (userId is null && context.Pending.Any(mission => mission.Priority == MissionPriority.Urgent && !preview.Known.Contains(mission.Id))) return (DispatchError.TripChanged, null);
        var planner = context.Planner();
        var list = new List<PlannerMission>();
        foreach (var wanted in chosen.Missions)
        {
            if (context.Pending.FirstOrDefault(mission => mission.Id == wanted.Id) is not { } mission || !DispatchPlanner.Fits(planned, list, mission)) return (DispatchError.TripChanged, null);
            if (!planner.CanReach(planned, mission)) return (DispatchError.NoRoute, null);
            list.Add(mission);
        }
        if (list.Count == 0) return (DispatchError.TripChanged, null);
        if (planned.Battery < planner.BatteryNeeded(planned, list)) return (DispatchError.RobotNotReady, null);

        var evaluation = planner.Evaluate(new Dictionary<Guid, List<PlannerMission>> { [planned.Id] = list }, fixedOrder: true);
        var route = evaluation.Trips.Single();
        var missions = await db.Missions.Include(mission => mission.Item).Where(mission => preview.Known.Contains(mission.Id) && mission.TripId == null).ToDictionaryAsync(mission => mission.Id, ct);
        var plan = Plan(userId, zone, context, route, evaluation, preview, now);
        var planTrip = plan.Trips.Single();
        var stops = planTrip.Stops.OrderBy(stop => stop.Seq).ToList();
        var tasks = plan.Tasks.OrderBy(task => task.SlotNo).ToList();
        var locationIds = stops.Select(stop => stop.LocationId).Distinct().ToList();
        var locations = await db.Locations.AsNoTracking().Where(location => locationIds.Contains(location.Id)).ToDictionaryAsync(location => location.Id, ct);
        var nodes = stops.Select(stop => (stop.Seq, locations[stop.LocationId].MapNodeCode)).ToList();
        var start = context.Routes.Start(planned.Home, robot.CurrentX, robot.CurrentY, nodes[0].MapNodeCode);
        if (RobotPaths.Build(context.Routes, start, nodes, planned.Home) is not { } leg) return (DispatchError.NoRoute, null);

        db.DispatchPlans.Add(plan);
        var trip = new Trip
        {
            Id = Guid.NewGuid(), TripCode = await db.NextTripCodeAsync(ct), ZoneId = zone.Id, RobotId = robot.Id, MapVersionId = context.Map.Id, PlanId = plan.Id, Kind = TripKind.Delivery,
            DispatchedByUserId = userId, CreatedAt = now, DispatchedAt = now, Status = TripStatus.Dispatched
        };
        db.Trips.Add(trip);
        foreach (var stop in stops)
            db.TripStops.Add(new TripStop { Id = Guid.NewGuid(), TripId = trip.Id, Seq = stop.Seq, LocationId = stop.LocationId, Action = stop.Action, Status = TripStopStatus.Pending });
        var reason = userId is null ? $"{robot.RobotCode} tự nhận chuyến {trip.TripCode}" : $"Operator cho {robot.RobotCode} đi, chuyến {trip.TripCode}";
        foreach (var task in tasks)
        {
            var mission = missions[task.MissionId];
            db.MissionStatusHistories.Add(new MissionStatusHistory { Id = Guid.NewGuid(), MissionId = mission.Id, ChangedAt = now, ChangedByUserId = userId, FromStatus = mission.Status, ToStatus = MissionStatus.Assigned, Reason = reason });
            (mission.TripId, mission.SlotNo, mission.Status, mission.PinnedRobotId, mission.HeldAt) = (trip.Id, task.SlotNo, MissionStatus.Assigned, null, null);
            mission.Version++;
        }
        robot.State = RobotState.OnTrip;
        var log = new ActivityLog
        {
            UserId = userId, Timestamp = now, Action = "TRIP_DISPATCHED", TargetObject = $"Trip:{trip.Id:D}", ZoneId = zone.Id, EventKind = "ok",
            DisplayText = $"{robot.RobotCode} nhận chuyến {trip.TripCode}: lấy hàng ở {locations[stops[0].LocationId].Name}, {tasks.Count} ngăn, giao {stops.Count - 1} khoa"
                + (userId is not null ? " (Operator cho đi)" : plan.Source == DispatchPlanSource.Ai ? " (AI chọn)" : " (xếp dự phòng)")
        };
        db.ActivityLogs.Add(log);
        var commandId = Guid.NewGuid();
        db.RobotCommandOutbox.Add(new RobotCommandOutbox
        {
            Id = commandId, CommandType = "DISPATCH_TRIP", RobotId = robot.Id, TripId = trip.Id, PlanId = plan.Id, Topic = $"rmms/v1/{robot.RobotCode}/order",
            PayloadJson = Order(commandId, trip, robot, stops, tasks, missions, locations, await RobotOrderStops.LoadAsync(db, ct), leg, now),
            Status = RobotCommandOutboxStatus.Pending, AttemptCount = 0, NextAttemptAt = now, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return (null, async () =>
        {
            if (missionRealtime is not null)
            {
                foreach (var task in tasks)
                    await missionRealtime.PublishTaskUpdatedAsync(floor, new MissionRealtimeUpdate(task.MissionId, "ASSIGNED", robot.Id, task.SlotNo, reason), ct);
                await missionRealtime.PublishQueueChangedAsync(floor, await db.CountWaitingAsync(zone.Id, ct), ct);
            }
            if (tripRealtime is not null)
                await tripRealtime.PublishUpdatedAsync(floor, new TripRealtimeUpdate(trip.Id, stops[0].Seq,
                    stops.Select(stop => new TripRealtimeStop(stop.Seq, DatabaseNames.Of(stop.Action), "PENDING")).ToList(),
                    tasks.Select(task => new TripRealtimeSlot(task.MissionId, task.SlotNo, "ASSIGNED")).ToList()), ct);
            await PublishActivityAsync(floor, log, ct);
        });
    }

    /// <summary>The record of this trip for the dispatch history: what was chosen, by whom, and how good it was.</summary>
    private static DispatchPlan Plan(Guid? userId, Zone zone, PlanningContext context, PlannedTrip route, PlanEvaluation evaluation, DispatchPreview preview, DateTime now)
    {
        var compared = preview.Compared;
        var plan = new DispatchPlan
        {
            Id = Guid.NewGuid(), ZoneId = zone.Id, Status = DispatchPlanStatus.Released, Source = preview.Source ?? DispatchPlanSource.Fallback, CreatedAt = now, ReleasedAt = now,
            ReleasedByUserId = userId, Version = 1, CandidateRobotIds = [route.RobotId], ManualEditCount = route.Missions.Count(mission => mission.RobotId is not null),
            Reason = userId is not null ? "Operator cho đi" : "Robot sẵn sàng thì tự đi",
            EstimatedDistanceM = Round(route.DistanceM), EstimatedDurationSec = (int)Math.Max(0, (route.Back - now).TotalSeconds),
            LateMinutes = Round(compared?.Late ?? 0), BaselineLateMinutes = Round(compared?.FirstComeLate ?? 0), BaselineLateCount = compared?.FirstComeLateCount,
            AverageDeliverySec = compared?.AverageSec, BaselineAverageDeliverySec = compared?.FirstComeAverageSec
        };
        var trip = new DispatchPlanTrip
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, RobotId = route.RobotId, MapVersionId = context.Map!.Id, PickupLocationId = context.LocationsByNode[route.Pickup], Seq = 1,
            EstimatedStartAt = now, EstimatedEndAt = route.Back, EstimatedDistanceM = Round(route.DistanceM)
        };
        plan.Trips.Add(trip);
        trip.Stops.Add(new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = trip.Id, Seq = 1, LocationId = trip.PickupLocationId.Value, Action = TripStopAction.Pickup, EstimatedArrivedAt = route.PickupAt });
        // One pickup, then one stop per department; compartments for the same department in a row share the stop.
        DispatchPlanStop? last = null;
        foreach (var (mission, slot) in route.Missions.Select((mission, index) => (mission, index + 1)))
        {
            var (delivery, location) = (evaluation.Deliveries[mission.Id], context.LocationsByNode[mission.Dest]);
            if (last?.LocationId != location)
            {
                last = new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = trip.Id, Seq = trip.Stops.Count + 1, LocationId = location, Action = TripStopAction.Drop, EstimatedArrivedAt = delivery.Done };
                trip.Stops.Add(last);
            }
            plan.Tasks.Add(new DispatchPlanTask
            {
                Id = Guid.NewGuid(), PlanId = plan.Id, MissionId = mission.Id, PlanTripId = trip.Id, DeliveryPlanStopId = last.Id, Status = DispatchPlanTaskStatus.Assigned, SlotNo = slot,
                Priority = mission.Priority, EstimatedDeliveryAt = delivery.Done, LateReason = evaluation.Reasons.GetValueOrDefault(mission.Id)?.Why
            });
        }
        return plan;
    }

    /// <summary>A mission that will miss its appointment is told once, before it happens.</summary>
    private async Task AnnounceLateAsync(string floor, DispatchPreview preview, CancellationToken ct)
    {
        var late = preview.Trips.SelectMany(trip => trip.Missions).Select(mission => (mission.Id, mission.Late, mission.LateReason, mission.Eta))
            .Concat(preview.Waiting.Select(pair => (Id: pair.Key, pair.Value.Late, pair.Value.LateReason, pair.Value.Eta))).Where(mission => mission.Late is > 0).ToList();
        board.ForgetLate(id => preview.Known.Contains(id) && late.All(mission => mission.Id != id));
        var news = late.Where(mission => board.AnnounceLate(mission.Id)).ToList();
        if (news.Count == 0) return;
        var ids = news.Select(mission => mission.Id).ToList();
        var missions = await db.Missions.AsNoTracking().Where(mission => ids.Contains(mission.Id)).Select(mission => new { mission.Id, mission.MissionCode, mission.DeadlineAt, mission.ZoneId }).ToListAsync(ct);
        foreach (var (mission, expected) in missions.Join(news, mission => mission.Id, item => item.Id, (mission, item) => (mission, item)))
        {
            var text = $"{mission.MissionCode} hẹn {VietnamTime.Clock(mission.DeadlineAt!.Value)}, dự kiến {VietnamTime.Clock(expected.Eta)} mới tới. {expected.LateReason}";
            var log = new ActivityLog { Timestamp = clock.GetUtcNow().UtcDateTime, Action = "TASK_LATE_EXPECTED", TargetObject = $"Mission:{mission.Id:D}", ZoneId = mission.ZoneId, EventKind = "warn", DisplayText = text };
            db.ActivityLogs.Add(log);
            await db.SaveChangesAsync(ct);
            await PublishActivityAsync(floor, log, ct);
            if (toasts is not null) await toasts.ToastAsync(floor, text, "warn", "SC-11", ct);
        }
    }

    private async Task PublishActivityAsync(string floor, ActivityLog log, CancellationToken ct)
    {
        if (activityRealtime is not null) await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(log.Timestamp, log.Action, log.TargetObject, log.UserId), ct);
    }

    // NO KEY: rows that only refer to the floor (logs, missions, robot events) are written meanwhile. With FOR UPDATE they waited, and a robot event
    // that held its robot and a choice that needed it waited for each other until PostgreSQL ended one (40P01).
    private Task<Zone?> LockZoneAsync(string floor, CancellationToken ct) =>
        db.Zones.FromSqlInterpolated($"SELECT * FROM public.\"Zones\" WHERE \"Code\" = {floor} FOR NO KEY UPDATE").SingleOrDefaultAsync(ct);

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private static decimal Round(double value) => Math.Round((decimal)value, 2);

    private static string Order(Guid commandId, Trip trip, Robot robot, IReadOnlyList<DispatchPlanStop> stops, IReadOnlyList<DispatchPlanTask> tasks, IReadOnlyDictionary<Guid, Mission> missions,
        IReadOnlyDictionary<Guid, Location> locations, RobotOrderStops orderStops, RobotPaths.Leg leg, DateTime now) => JsonSerializer.Serialize(new
        {
            orderId = trip.TripCode,
            commandId,
            robotId = robot.RobotCode,
            mapVersionId = trip.MapVersionId,
            issuedAt = new DateTimeOffset(now, TimeSpan.Zero),
            // contracts/mqtt.md names the delivery stop DELIVER; DROP is only the database name.
            stops = stops.Select(stop => orderStops.Stop(stop.Seq, locations[stop.LocationId].MapNodeCode, stop.Action,
                (stop.Action == TripStopAction.Pickup ? tasks : tasks.Where(task => task.DeliveryPlanStopId == stop.Id)).Select(task => missions[task.MissionId]).ToList())).ToList(),
            path = leg.Path,
            returnPath = leg.ReturnPath,
            compartments = tasks.Select(task => (task.SlotNo, Mission: missions[task.MissionId])).Select(task => new
            {
                slot = task.SlotNo, taskId = task.Mission.MissionCode, item = task.Mission.ItemCodeSnapshot ?? task.Mission.Item?.Code, qty = task.Mission.Quantity,
                expectedKg = task.Mission.WeightKgSnapshot
            }).ToList()
        });
}
