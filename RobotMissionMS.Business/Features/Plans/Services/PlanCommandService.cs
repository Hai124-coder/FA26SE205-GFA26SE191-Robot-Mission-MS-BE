using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

public sealed class PlanCommandService(RobotMissionDbContext db, TimeProvider? timeProvider = null, IMissionRealtimePublisher? realtime = null,
    IActivityRealtimePublisher? activityRealtime = null, IPlanRealtimePublisher? planRealtime = null, ITripRealtimePublisher? tripRealtime = null,
    IAiScheduler? ai = null, IAiDownReporter? aiDown = null, IToastPublisher? toasts = null) : IPlanCommandService
{
    private const string OperatorReason = "Lập lại theo yêu cầu Operator", StaleReason = "Lập lại vì robot thay đổi", AutoDraftSkipped = "PLAN_AUTO_DRAFT_SKIPPED";
    /// <summary>autoDraft of engine.js does not announce a new draft again within 45 seconds.</summary>
    private static readonly TimeSpan QuietDraft = TimeSpan.FromSeconds(45);
    /// <summary>How often the AI is asked for one plan: a mission that comes in while it answers is not in its answer.</summary>
    private const int MaxAiAsks = 3;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<PlanCommandResult> CreateDraftAsync(Guid? userId, string floor, CancellationToken cancellationToken = default, string? reason = null)
    {
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(floor)) return PlanCommandResult.Failure(PlanCommandError.InvalidRequest);
        return await DraftWithAiAsync(userId, floor.Trim(), reason, false, cancellationToken);
    }

    public async Task<bool> IncludeNewMissionsAsync(string floor, string reason, CancellationToken cancellationToken = default) =>
        await DraftLacksMissionsAsync(floor, cancellationToken)
        && await DraftWithAiAsync(null, floor, reason, true, cancellationToken) is { IsSuccess: true, PlanId: not null };

    private async Task<PlanCommandResult> DraftWithAiAsync(Guid? userId, string floor, string? reason, bool forNewMissions, CancellationToken cancellationToken)
    {
        for (var asks = 1; ; asks++)
        {
            var answer = await AskAiAsync(floor, cancellationToken);
            var created = await db.RunWithRetryAsync(() => CreateAsync(userId, floor, answer, asks == MaxAiAsks, forNewMissions, cancellationToken, reason), cancellationToken);
            if (created is null)
            {
                db.ChangeTracker.Clear();
                continue;
            }
            await ReportAiAsync(answer, cancellationToken);
            return created;
        }
    }

    /// <summary>Null: a mission came in while the AI was answering, so the AI is to be asked again. With lastAnswer the answer is used as it is.</summary>
    private async Task<PlanCommandResult?> CreateAsync(Guid? userId, string floor, AiAnswer answer, bool lastAnswer, bool forNewMissions, CancellationToken cancellationToken, string? reason)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        // One plan at a time per floor. NO KEY: rows that only refer to the floor (logs, missions, robot events) are written meanwhile. FOR UPDATE
        // made them wait, and a robot event that held its robot and a plan that needed it waited for each other until PostgreSQL ended one (40P01).
        var zone = await db.Zones.FromSqlInterpolated($"SELECT * FROM public.\"Zones\" WHERE \"Code\" = {floor.Trim()} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (zone is null) return PlanCommandResult.Failure(PlanCommandError.FloorNotFound);
        if (!zone.IsActive) return PlanCommandResult.Failure(PlanCommandError.FloorInactive);
        // D4: the map of a floor under maintenance may still change, so no plan is made on it. The missions stay in the queue.
        if (zone.OperationMode != ZoneMode.Normal) return PlanCommandResult.Failure(PlanCommandError.PlanningPaused);
        // Looked at again on the locked floor: meanwhile the Operator changed the draft or released it, or another order brought the missions in.
        if (forNewMissions && !await DraftLacksMissionsAsync(zone.Code, cancellationToken)) return PlanCommandResult.Success(null);

        var now = clock.GetUtcNow().UtcDateTime;
        var context = await PlanningContext.LoadAsync(db, zone, now, cancellationToken);
        if (context is null) return PlanCommandResult.Failure(PlanCommandError.QueueConfigurationInvalid);
        if (context.Missions.Count == 0) return PlanCommandResult.Failure(PlanCommandError.NoPendingTasks);
        if (context.Map is null) return PlanCommandResult.Failure(PlanCommandError.MapNotPublished);
        // The new mission would be left waiting although a robot is free.
        if (!lastAnswer && answer.Misses(context)) return null;
        var previous = await db.DispatchPlans.Where(plan => plan.ZoneId == zone.Id && plan.Status == DispatchPlanStatus.Draft).SingleOrDefaultAsync(cancellationToken);
        if (previous is not null)
        {
            // Saved before the new draft is added: the database allows one draft per floor.
            previous.Status = DispatchPlanStatus.Discarded; previous.DiscardedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }

        var planner = context.Planner();
        // The answer is checked again on the locked floor: a robot or mission may have changed during the call (then the fallback plans).
        var assign = answer.Reply is { } reply ? AiPlanning.Assign(context, reply) : null;
        // buildPlan() of engine.js: the AI keeps its assignment and the stops get their best order; the fallback keeps its order.
        var evaluation = assign is null ? planner.Evaluate(planner.Fallback(context.Ready), fixedOrder: true) : planner.Evaluate(assign, fixedOrder: false);
        var plan = new DispatchPlan
        {
            Id = Guid.NewGuid(), ZoneId = zone.Id, Status = DispatchPlanStatus.Draft, Source = assign is null ? DispatchPlanSource.Fallback : DispatchPlanSource.Ai,
            Reason = reason ?? OperatorReason,
            CreatedByUserId = userId, CreatedAt = now, Version = 1, CandidateRobotIds = context.Ready.Select(robot => robot.Id).ToArray()
        };
        db.DispatchPlans.Add(plan);
        Write(plan, context, evaluation, []);
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "PLAN_DRAFT_CREATED", TargetObject = Target(plan), ZoneId = zone.Id });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            await PublishDraftAsync(zone.Code, cancellationToken);
        }
        return PlanCommandResult.Success(plan.Id);
    }

    public async Task RefreshDraftAsync(Guid? userId, string floor, string reason, Guid? missionId, CancellationToken cancellationToken = default)
    {
        var draft = await db.DispatchPlans.Include(plan => plan.Tasks).AsNoTracking()
            .SingleOrDefaultAsync(plan => plan.Zone.Code == floor && plan.Status == DispatchPlanStatus.Draft, cancellationToken);
        if (draft is null || missionId is { } id && draft.Tasks.All(task => task.MissionId != id)) return;
        var made = await db.CountWaitingAsync(draft.ZoneId, cancellationToken) > 0 ? await CreateDraftAsync(userId, floor, cancellationToken, reason) : null;
        if (made is null or { Error: PlanCommandError.PlanningPaused }) await DiscardCurrentAsync(userId, floor, PlanVersion.Of(draft), cancellationToken);
        await PublishDraftAsync(floor, cancellationToken);
    }

    public async Task AutoDraftAsync(Guid robotId, CancellationToken cancellationToken = default)
    {
        var robot = await db.Robots.AsNoTracking().Include(value => value.Zone).SingleOrDefaultAsync(value => value.Id == robotId, cancellationToken);
        if (robot is null || robot.State != RobotState.Available || robot.Zone.OperationMode != ZoneMode.Normal) return;
        var waiting = await db.Missions.AsNoTracking().CountAsync(mission => mission.ZoneId == robot.ZoneId
            && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled), cancellationToken);
        if (!await db.Missions.AnyAsync(mission => mission.ZoneId == robot.ZoneId && mission.MissionType.RobotTypeId == robot.RobotTypeId
                && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled), cancellationToken)) return;
        AiAnswer answer; ActivityLog? log; var asks = 0;
        do
        {
            answer = await DraftEditedAsync(robot.ZoneId, cancellationToken) ? AiAnswer.Off : await AskAiAsync(robot.Zone.Code, cancellationToken);
            asks++;
            log = await db.RetryOnConflictAsync(() => SaveAutoDraftAsync(robot, waiting, answer, asks == MaxAiAsks, cancellationToken), cancellationToken);
        } while (log is null && answer.Reply is not null && asks < MaxAiAsks);
        if (log is null || db.Database.CurrentTransaction is not null) return;
        if (log.Action != AutoDraftSkipped) await PublishDraftAsync(robot.Zone.Code, cancellationToken);
        await PublishActivityAsync(robot.Zone.Code, log, cancellationToken);
        if (log.EventKind == "draft" && toasts is not null) await toasts.ToastAsync(robot.Zone.Code, log.DisplayText!, "draft", "SC-11", cancellationToken);
        await ReportAiAsync(answer, cancellationToken);
    }

    /// <summary>The line written in the log; null when no draft could be made.</summary>
    private async Task<ActivityLog?> SaveAutoDraftAsync(Robot robot, int waiting, AiAnswer answer, bool lastAnswer, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        await db.Zones.FromSqlInterpolated($"SELECT * FROM public.\"Zones\" WHERE \"Id\" = {robot.ZoneId} FOR NO KEY UPDATE").SingleAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var edited = await DraftEditedAsync(robot.ZoneId, cancellationToken);
        ActivityLog log;
        if (edited)
            // BR-14: what the Operator changed by hand is not thrown away.
            log = new ActivityLog { Timestamp = now, Action = AutoDraftSkipped, TargetObject = $"Robot:{robot.Id:D}", ZoneId = robot.ZoneId, EventKind = "draft",
                DisplayText = $"{robot.RobotCode} vừa rảnh nhưng kế hoạch đang có chỉnh tay. Bấm “Lập lại kế hoạch” nếu muốn đưa {robot.RobotCode} vào." };
        else
        {
            var quiet = await db.ActivityLogs.AnyAsync(entry => entry.ZoneId == robot.ZoneId && entry.Action == "PLAN_AUTO_DRAFTED" && entry.Timestamp > now - QuietDraft, cancellationToken);
            var created = await CreateAsync(null, robot.Zone.Code, answer, lastAnswer, false, cancellationToken, $"Tự soạn vì {robot.RobotCode} vừa rảnh");
            if (created is not { IsSuccess: true }) return null;
            var trips = await db.DispatchPlanTrips.CountAsync(trip => trip.PlanId == created.PlanId, cancellationToken);
            log = new ActivityLog { Timestamp = now, Action = "PLAN_AUTO_DRAFTED", TargetObject = $"DispatchPlan:{created.PlanId:D}", ZoneId = robot.ZoneId };
            if (trips > 0 && !quiet)
                (log.EventKind, log.DisplayText) = ("draft", $"Có kế hoạch mới cho {waiting} nhiệm vụ đang chờ vì {robot.RobotCode} vừa rảnh. Mở “Kế hoạch điều phối” để phát lệnh.");
        }
        db.ActivityLogs.Add(log);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return log;
    }

    public Task<PlanCommandResult> ReassignTaskAsync(Guid userId, string floor, Guid taskId, Guid? robotId, PlanVersion version, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => ReassignTaskOnceAsync(userId, floor, taskId, robotId, version, cancellationToken), cancellationToken);

    private async Task<PlanCommandResult> ReassignTaskOnceAsync(Guid userId, string floor, Guid taskId, Guid? robotId, PlanVersion version, CancellationToken cancellationToken)
    {
        if (!Valid(userId, floor, version) || taskId == Guid.Empty) return PlanCommandResult.Failure(PlanCommandError.InvalidRequest);
        await using var transaction = await BeginAsync(cancellationToken);
        var (plan, context, error) = await OpenDraftAsync(floor, version, cancellationToken);
        if (error is not null) return error;
        var mission = context!.Pending.FirstOrDefault(value => value.Id == taskId);
        if (mission is null) return PlanCommandResult.Failure(PlanCommandError.TaskNotFound);
        var assign = CurrentAssign(plan!, context);
        foreach (var list in assign.Values) list.RemoveAll(value => value.Id == taskId);
        if (robotId is { } id)
        {
            var robot = context.Robots.FirstOrDefault(value => value.Id == id);
            var code = robot?.Code ?? await db.Robots.Where(value => value.Id == id).Select(value => value.RobotCode).SingleAsync(cancellationToken);
            if (robot is null || !assign.TryGetValue(id, out var target)) return PlanCommandResult.RobotFailure(PlanCommandError.RobotNotInPlan, code);
            if (!DispatchPlanner.Fits(robot, target, mission))
                return target.Count >= robot.Slots ? PlanCommandResult.RobotFailure(PlanCommandError.SlotFull, code, robot.Slots) : PlanCommandResult.RobotFailure(PlanCommandError.PickupMismatch, code);
            var needed = context.Planner().BatteryNeeded(robot, [.. target, mission]);
            if (robot.Battery < needed) return PlanCommandResult.BatteryFailure(code, robot.Battery, needed);
            target.Add(mission);
        }
        await RecomposeAsync(plan!, context, assign, robotId is null ? [taskId] : [], 1, cancellationToken);
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = clock.GetUtcNow().UtcDateTime, Action = "PLAN_TASK_REASSIGNED", TargetObject = $"Mission:{taskId:D}", ZoneId = plan!.ZoneId });
        await db.SaveChangesAsync(cancellationToken);
        return await FinishEditAsync(transaction, plan, floor, cancellationToken);
    }

    public Task<PlanCommandResult> ChangeTaskPriorityAsync(Guid userId, string floor, Guid taskId, string priority, PlanVersion version, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => ChangeTaskPriorityOnceAsync(userId, floor, taskId, priority, version, cancellationToken), cancellationToken);

    private async Task<PlanCommandResult> ChangeTaskPriorityOnceAsync(Guid userId, string floor, Guid taskId, string priority, PlanVersion version, CancellationToken cancellationToken)
    {
        if (!Valid(userId, floor, version) || taskId == Guid.Empty) return PlanCommandResult.Failure(PlanCommandError.InvalidRequest);
        await using var transaction = await BeginAsync(cancellationToken);
        var (plan, context, error) = await OpenDraftAsync(floor, version, cancellationToken);
        if (error is not null) return error;
        if (!context!.Missions.ContainsKey(taskId)) return PlanCommandResult.Failure(PlanCommandError.TaskNotFound);
        if (!DatabaseNames.TryParse<MissionPriority>(priority, out var value)) return PlanCommandResult.Failure(PlanCommandError.PriorityInvalid);
        // Changes the mission itself (setPriority of engine.js), then the order inside the trips is searched again.
        var mission = await db.Missions.SingleAsync(item => item.Id == taskId, cancellationToken);
        mission.Priority = value; mission.Version++;
        context = context.WithPriority(taskId, value);
        await RecomposeAsync(plan!, context, CurrentAssign(plan!, context), [], 1, cancellationToken);
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = clock.GetUtcNow().UtcDateTime, Action = "PLAN_TASK_PRIORITY_CHANGED", TargetObject = $"Mission:{taskId:D}", ZoneId = plan!.ZoneId });
        await db.SaveChangesAsync(cancellationToken);
        var result = await FinishEditAsync(transaction, plan, floor, cancellationToken);
        if (transaction is not null && realtime is not null)
        {
            await realtime.PublishTaskUpdatedAsync(floor.Trim(), new MissionRealtimeUpdate(mission.Id, DatabaseNames.Of(mission.Status), null, null, "PLAN_PRIORITY_CHANGED"), cancellationToken);
            await realtime.PublishQueueChangedAsync(floor.Trim(), await db.CountWaitingAsync(plan.ZoneId, cancellationToken), cancellationToken);
        }
        return result;
    }

    public Task<PlanCommandResult> RemoveTripAsync(Guid userId, string floor, Guid robotId, PlanVersion version, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => RemoveTripOnceAsync(userId, floor, robotId, version, cancellationToken), cancellationToken);

    private async Task<PlanCommandResult> RemoveTripOnceAsync(Guid userId, string floor, Guid robotId, PlanVersion version, CancellationToken cancellationToken)
    {
        if (!Valid(userId, floor, version) || robotId == Guid.Empty) return PlanCommandResult.Failure(PlanCommandError.InvalidRequest);
        await using var transaction = await BeginAsync(cancellationToken);
        var (plan, context, error) = await OpenDraftAsync(floor, version, cancellationToken);
        if (error is not null) return error;
        var trip = plan!.Trips.SingleOrDefault(item => item.RobotId == robotId);
        if (trip is null) return PlanCommandResult.Failure(PlanCommandError.TripNotFound);
        var assign = CurrentAssign(plan, context!);
        var moved = assign.GetValueOrDefault(robotId)?.Select(mission => mission.Id).ToList() ?? [];
        if (assign.ContainsKey(robotId)) assign[robotId] = [];
        // dropTrip of engine.js moves the missions one by one, so every mission counts as one manual edit.
        await RecomposeAsync(plan, context!, assign, [.. moved], Math.Max(1, moved.Count), cancellationToken);
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = clock.GetUtcNow().UtcDateTime, Action = "PLAN_TRIP_REMOVED", TargetObject = $"Robot:{robotId:D}", ZoneId = plan.ZoneId });
        await db.SaveChangesAsync(cancellationToken);
        return await FinishEditAsync(transaction, plan, floor, cancellationToken);
    }

    public Task<PlanCommandResult> DiscardCurrentAsync(Guid? userId, string floor, PlanVersion? version, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => DiscardCurrentOnceAsync(userId, floor, version, cancellationToken), cancellationToken);

    private async Task<PlanCommandResult> DiscardCurrentOnceAsync(Guid? userId, string floor, PlanVersion? version, CancellationToken cancellationToken)
    {
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(floor) || version is { Number: <= 0 }) return PlanCommandResult.Failure(PlanCommandError.InvalidRequest);
        await using var transaction = await BeginAsync(cancellationToken);
        var plan = await LockDraftAsync(floor, cancellationToken);
        if (plan is null) return PlanCommandResult.Success(null);
        if (version is not null && !version.Matches(plan)) return PlanCommandResult.Failure(PlanCommandError.VersionConflict);
        var now = clock.GetUtcNow().UtcDateTime;
        plan.Status = DispatchPlanStatus.Discarded; plan.DiscardedAt = now; plan.Version++;
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "PLAN_DRAFT_DISCARDED", TargetObject = Target(plan), ZoneId = plan.ZoneId });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            await PublishDraftAsync(floor.Trim(), cancellationToken);
        }
        return PlanCommandResult.Success(plan.Id);
    }

    public async Task<PlanCommandResult> ReleaseCurrentAsync(Guid userId, string floor, PlanVersion version, CancellationToken cancellationToken = default)
    {
        if (!Valid(userId, floor, version)) return PlanCommandResult.Failure(PlanCommandError.InvalidRequest);
        // The draft is locked and released in one transaction, so a second run after a lost connection cannot send it twice.
        var release = await db.RunWithRetryAsync(() => ReleaseAsync(userId, floor, version, cancellationToken), cancellationToken);
        if (release.Stale is { } stale) return await RedraftStaleAsync(userId, floor.Trim(), stale, cancellationToken);
        if (release.Publish is not null) await release.Publish();
        return release.Result;
    }

    private sealed record Release(PlanCommandResult Result, IReadOnlyList<string>? Stale = null, Func<Task>? Publish = null);

    private async Task<Release> ReleaseAsync(Guid userId, string floor, PlanVersion version, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginAsync(cancellationToken);
        var (plan, context, error) = await OpenDraftAsync(floor, version, cancellationToken);
        if (error is not null) return new(error);
        // D4: a floor under maintenance sends no new trip; the trips already running finish.
        if (context!.Zone.OperationMode != ZoneMode.Normal) return new(PlanCommandResult.Failure(PlanCommandError.FloorMaintenance));
        var trips = plan!.Trips.Where(trip => trip.Tasks.Any(task => task.Status == DispatchPlanTaskStatus.Assigned)).OrderBy(trip => trip.Seq).ToList();
        if (trips.Count == 0) return new(PlanCommandResult.Failure(PlanCommandError.NoAssignedTasks));

        // Robots are checked again at the moment of release (docs/01 section 7).
        var robots = new Dictionary<Guid, Robot>();
        var stale = new List<string>();
        foreach (var planTrip in trips)
        {
            var robot = await db.LockRobotAsync(planTrip.RobotId, cancellationToken);
            if (robot is null || robot.ZoneId != plan.ZoneId || !PlanningContext.IsReady(robot, context!.MinBattery)
                || !context.Settings.Battery.Lasts(robot.Battery, (double)(planTrip.EstimatedDistanceM ?? 0))) stale.Add(robot?.RobotCode ?? planTrip.RobotId.ToString("D"));
            else robots[robot.Id] = robot;
        }
        var assignments = trips.SelectMany(trip => trip.Tasks).Where(task => task.Status == DispatchPlanTaskStatus.Assigned).ToList();
        var missionsChanged = assignments.Any(task => task.Mission.Status is not (MissionStatus.Pending or MissionStatus.Rescheduled) || task.Mission.TripId is not null);
        if (stale.Count > 0 || missionsChanged)
        {
            if (transaction is null) return new(PlanCommandResult.Failure(PlanCommandError.PlanStale));
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return new(PlanCommandResult.Failure(PlanCommandError.PlanStale), stale);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var locationIds = trips.SelectMany(trip => trip.Stops).Select(stop => stop.LocationId).Distinct().ToArray();
        var locations = await db.Locations.AsNoTracking().Where(location => locationIds.Contains(location.Id)).ToDictionaryAsync(location => location.Id, cancellationToken);
        var missionUpdates = new List<MissionRealtimeUpdate>();
        var tripUpdates = new List<TripRealtimeUpdate>();
        var logs = new List<ActivityLog>();
        var orderStops = await RobotOrderStops.LoadAsync(db, cancellationToken);
        var legs = new Dictionary<Guid, RobotPaths.Leg>();
        foreach (var planTrip in trips)
        {
            var home = context!.Robots.Single(robot => robot.Id == planTrip.RobotId).Home;
            var stopNodes = planTrip.Stops.OrderBy(stop => stop.Seq).Select(stop => (stop.Seq, locations[stop.LocationId].MapNodeCode)).ToList();
            var leg = RobotPaths.Build(context.Routes, home ?? stopNodes[0].MapNodeCode, stopNodes, home);
            if (leg is null) return new(PlanCommandResult.Failure(PlanCommandError.NoRoute));
            legs[planTrip.Id] = leg;
        }
        foreach (var planTrip in trips)
        {
            var robot = robots[planTrip.RobotId];
            var tasks = planTrip.Tasks.Where(task => task.Status == DispatchPlanTaskStatus.Assigned).OrderBy(task => task.SlotNo).ToList();
            var stops = planTrip.Stops.OrderBy(stop => stop.Seq).ToList();
            var trip = new Trip { Id = Guid.NewGuid(), TripCode = await db.NextTripCodeAsync(cancellationToken), ZoneId = plan.ZoneId, RobotId = robot.Id, MapVersionId = planTrip.MapVersionId,
                PlanId = plan.Id, Kind = TripKind.Delivery, DispatchedByUserId = userId, CreatedAt = now, DispatchedAt = now, Status = TripStatus.Dispatched };
            db.Trips.Add(trip);
            foreach (var stop in stops) db.TripStops.Add(new TripStop { Id = Guid.NewGuid(), TripId = trip.Id, Seq = stop.Seq, LocationId = stop.LocationId, Action = stop.Action, Status = TripStopStatus.Pending });
            foreach (var task in tasks)
            {
                var mission = task.Mission; var from = mission.Status;
                (mission.TripId, mission.SlotNo, mission.Status) = (trip.Id, task.SlotNo, MissionStatus.Assigned);
                mission.Version++;
                db.MissionStatusHistories.Add(new MissionStatusHistory { Id = Guid.NewGuid(), MissionId = mission.Id, ChangedAt = now, ChangedByUserId = userId, FromStatus = from, ToStatus = MissionStatus.Assigned, Reason = $"Phát lệnh {plan.PlanCode}" });
                missionUpdates.Add(new MissionRealtimeUpdate(mission.Id, "ASSIGNED", robot.Id, mission.SlotNo, $"Phát lệnh {plan.PlanCode}"));
            }
            robot.State = RobotState.OnTrip;
            logs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "TRIP_DISPATCHED", TargetObject = $"Trip:{trip.Id:D}", ZoneId = plan.ZoneId, EventKind = "ok",
                DisplayText = $"{robot.RobotCode} nhận chuyến {trip.TripCode}: lấy hàng ở {locations[stops[0].LocationId].Name}, {tasks.Count} ngăn, giao {stops.Count - 1} khoa" });
            var commandId = Guid.NewGuid();
            db.RobotCommandOutbox.Add(new RobotCommandOutbox
            {
                Id = commandId, CommandType = "DISPATCH_TRIP", RobotId = robot.Id, TripId = trip.Id, PlanId = plan.Id,
                Topic = $"rmms/v1/{robot.RobotCode}/order", PayloadJson = BuildDispatchPayload(commandId, trip, robot, stops, tasks, locations, orderStops, legs[planTrip.Id], now),
                Status = RobotCommandOutboxStatus.Pending, AttemptCount = 0, NextAttemptAt = now, CreatedAt = now, UpdatedAt = now
            });
            tripUpdates.Add(new TripRealtimeUpdate(trip.Id, stops[0].Seq, stops.Select(stop => new TripRealtimeStop(stop.Seq, DatabaseNames.Of(stop.Action), "PENDING")).ToList(),
                tasks.Select(task => new TripRealtimeSlot(task.MissionId, task.SlotNo, "ASSIGNED")).ToList()));
        }
        plan.Status = DispatchPlanStatus.Released; plan.ReleasedAt = now; plan.ReleasedByUserId = userId; plan.Version++;
        logs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "PLAN_RELEASED", TargetObject = Target(plan), ZoneId = plan.ZoneId, EventKind = "info",
            DisplayText = $"Operator phát lệnh {plan.PlanCode}: {trips.Count} chuyến chạy cùng lúc" });
        if (plan.Tasks.Count(task => task.Status == DispatchPlanTaskStatus.Waiting) is > 0 and var left)
            logs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "PLAN_TASKS_WAITING", TargetObject = Target(plan), ZoneId = plan.ZoneId, EventKind = "warn",
                DisplayText = $"{left} nhiệm vụ còn chờ robot rảnh" });
        db.ActivityLogs.AddRange(logs);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is null) return new(PlanCommandResult.Success(plan.Id));
        await transaction.CommitAsync(cancellationToken);

        return new(PlanCommandResult.Success(plan.Id), Publish: async () =>
        {
            var code = floor.Trim();
            if (realtime is not null)
            {
                foreach (var update in missionUpdates) await realtime.PublishTaskUpdatedAsync(code, update, cancellationToken);
                await realtime.PublishQueueChangedAsync(code, await db.CountWaitingAsync(plan.ZoneId, cancellationToken), cancellationToken);
            }
            if (tripRealtime is not null)
                foreach (var update in tripUpdates) await tripRealtime.PublishUpdatedAsync(code, update, cancellationToken);
            await PublishDraftAsync(code, cancellationToken);
            await PublishActivityAsync(code, logs[^1], cancellationToken);
        });
    }

    /// <summary>release() of engine.js when a robot changed: the plan is made again for the Operator to review, nothing is sent.</summary>
    private async Task<PlanCommandResult> RedraftStaleAsync(Guid userId, string floor, IReadOnlyList<string> stale, CancellationToken ct)
    {
        var redrafted = await CreateDraftAsync(userId, floor, ct, StaleReason);
        if (!redrafted.IsSuccess) await DiscardCurrentAsync(userId, floor, null, ct);
        var zoneId = await db.Zones.Where(zone => zone.Code == floor).Select(zone => zone.Id).SingleAsync(ct);
        var reason = stale.Count > 0 ? $"{string.Join(", ", stale)} không còn sẵn sàng khi phát lệnh" : "Có nhiệm vụ đã đổi trạng thái khi phát lệnh";
        var log = new ActivityLog { UserId = userId, Timestamp = clock.GetUtcNow().UtcDateTime, Action = "PLAN_REDRAFTED_ON_RELEASE", TargetObject = $"Zone:{zoneId:D}", ZoneId = zoneId,
            EventKind = "crit", DisplayText = $"{reason}. Hệ thống đã lập lại kế hoạch, Operator xem lại trước khi phát lệnh." };
        db.ActivityLogs.Add(log);
        await db.SaveChangesAsync(ct);
        await PublishActivityAsync(floor, log, ct);
        return PlanCommandResult.Failure(PlanCommandError.PlanStale, redrafted.PlanId);
    }

    /// <summary>
    /// Asks the AI before any transaction is opened, so the HTTP call holds no lock (docs/06 section 4). Inside a transaction of the
    /// caller it is not asked and the fallback plans. An answer that breaks a rule counts as the AI being down.
    /// </summary>
    private async Task<AiAnswer> AskAiAsync(string floor, CancellationToken ct)
    {
        if (ai is not { Enabled: true } || db.Database.CurrentTransaction is not null) return AiAnswer.Off;
        var zone = await db.Zones.AsNoTracking().SingleOrDefaultAsync(value => value.Code == floor, ct);
        if (zone is not { IsActive: true }) return AiAnswer.Off;
        var context = await PlanningContext.LoadAsync(db, zone, clock.GetUtcNow().UtcDateTime, ct);
        if (context?.Map is null || context.Missions.Count == 0) return AiAnswer.Off;
        var reply = await ai.PlanAsync(AiPlanning.Request(context), ct);
        return reply is not null && AiPlanning.Assign(context, reply) is not null
            ? new AiAnswer(reply, false) { Asked = context.Pending.Select(mission => mission.Id).ToHashSet() } : AiAnswer.Down;
    }

    private async Task ReportAiAsync(AiAnswer answer, CancellationToken ct)
    {
        if (aiDown is null) return;
        if (answer.Failed) await aiDown.ReportAsync(ct);
        else if (answer.Reply is not null) await aiDown.RecoveredAsync(ct);
    }

    private Task<bool> DraftEditedAsync(Guid zoneId, CancellationToken ct) =>
        db.DispatchPlans.AnyAsync(plan => plan.ZoneId == zoneId && plan.Status == DispatchPlanStatus.Draft && plan.ManualEditCount > 0, ct);

    /// <summary>The floor has a draft nobody changed by hand (BR-14), and a mission of the queue is not in it.</summary>
    private Task<bool> DraftLacksMissionsAsync(string floor, CancellationToken ct) =>
        db.DispatchPlans.AnyAsync(plan => plan.Zone.Code == floor && plan.Status == DispatchPlanStatus.Draft && plan.ManualEditCount == 0
            && db.Missions.Any(mission => mission.ZoneId == plan.ZoneId && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled)
                && !plan.Tasks.Any(task => task.MissionId == mission.Id)), ct);

    /// <summary>Reply null: the fallback plans. Failed: the AI was asked and did not give a usable plan. Asked: the missions it was asked about.</summary>
    private sealed record AiAnswer(AiPlanReply? Reply, bool Failed)
    {
        public static readonly AiAnswer Off = new(null, false), Down = new(null, true);
        public IReadOnlySet<Guid> Asked { get; init; } = new HashSet<Guid>();
        public bool Misses(PlanningContext context) => Reply is not null && context.Pending.Any(mission => !Asked.Contains(mission.Id));
    }

    private async Task<(DispatchPlan? Plan, PlanningContext? Context, PlanCommandResult? Error)> OpenDraftAsync(string floor, PlanVersion version, CancellationToken ct)
    {
        var plan = await LockDraftAsync(floor, ct);
        if (plan is null) return (null, null, PlanCommandResult.Failure(PlanCommandError.NoCurrentPlan));
        if (!version.Matches(plan)) return (null, null, PlanCommandResult.Failure(PlanCommandError.VersionConflict));
        var zone = await db.Zones.AsNoTracking().SingleAsync(value => value.Id == plan.ZoneId, ct);
        var context = await PlanningContext.LoadAsync(db, zone, clock.GetUtcNow().UtcDateTime, ct);
        return context is null ? (null, null, PlanCommandResult.Failure(PlanCommandError.QueueConfigurationInvalid)) : (plan, context, null);
    }

    private async Task<PlanCommandResult> FinishEditAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction, DispatchPlan plan, string floor, CancellationToken ct)
    {
        if (transaction is null) return PlanCommandResult.Success(plan.Id);
        await transaction.CommitAsync(ct);
        await PublishDraftAsync(floor.Trim(), ct);
        return PlanCommandResult.Success(plan.Id);
    }

    /// <summary>currentAssign() of engine.js: robots of the draft in their order, each with its missions in stop order.</summary>
    private static Dictionary<Guid, List<PlannerMission>> CurrentAssign(DispatchPlan plan, PlanningContext context)
    {
        var known = context.Robots.Select(robot => robot.Id).ToHashSet();
        var pending = context.Pending.ToDictionary(mission => mission.Id);
        var assign = plan.CandidateRobotIds.Where(known.Contains).Distinct().ToDictionary(id => id, _ => new List<PlannerMission>());
        foreach (var trip in plan.Trips.OrderBy(trip => trip.Seq).Where(trip => known.Contains(trip.RobotId)))
            assign[trip.RobotId] = trip.Tasks.Where(task => task.Status == DispatchPlanTaskStatus.Assigned).OrderBy(task => task.SlotNo)
                .Select(task => pending.GetValueOrDefault(task.MissionId)).OfType<PlannerMission>().ToList();
        return assign;
    }

    /// <summary>replanManual() of engine.js: the assignment is kept, the order inside each trip is searched again.</summary>
    private async Task RecomposeAsync(DispatchPlan plan, PlanningContext context, Dictionary<Guid, List<PlannerMission>> assign, IReadOnlyCollection<Guid> unassigned, int edits, CancellationToken ct)
    {
        var evaluation = context.Planner().Evaluate(assign, fixedOrder: false);
        // Rows are removed and saved first: trips and stops have unique numbers inside the draft.
        db.DispatchPlanTasks.RemoveRange(plan.Tasks);
        foreach (var trip in plan.Trips) db.DispatchPlanStops.RemoveRange(trip.Stops);
        db.DispatchPlanTrips.RemoveRange(plan.Trips);
        await db.SaveChangesAsync(ct);
        plan.Tasks.Clear(); plan.Trips.Clear();
        Write(plan, context, evaluation, unassigned);
        plan.ManualEditCount += edits; plan.Version++;
    }

    private void Write(DispatchPlan plan, PlanningContext context, PlanEvaluation evaluation, IReadOnlyCollection<Guid> unassigned)
    {
        var now = context.Settings.Now;
        (plan.LateMinutes, plan.Score, plan.EstimatedDistanceM, plan.EstimatedDurationSec) = (Round(evaluation.Late), Round(evaluation.Sum), Round(evaluation.DistanceM), Seconds(evaluation.Finish, now));
        var baseline = context.Planner().Baseline(context.Robots.Where(robot => plan.CandidateRobotIds.Contains(robot.Id)).ToList(), evaluation);
        (plan.BaselineLateMinutes, plan.BaselineScore, plan.BaselineDistanceM, plan.BaselineDurationSec, plan.BaselineLateCount) =
            (Round(baseline.Late), Round(baseline.Sum), Round(baseline.DistanceM), Seconds(baseline.Finish, now), baseline.Reasons.Count);
        var sequence = 1;
        foreach (var planned in evaluation.Trips)
        {
            var trip = new DispatchPlanTrip { Id = Guid.NewGuid(), PlanId = plan.Id, RobotId = planned.RobotId, MapVersionId = context.Map!.Id, PickupLocationId = context.LocationsByNode[planned.Pickup],
                Seq = sequence++, EstimatedStartAt = now, EstimatedEndAt = planned.Back, EstimatedDistanceM = Round(planned.DistanceM) };
            Add(plan.Trips, trip, db.DispatchPlanTrips);
            var pickup = new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = trip.Id, Seq = 1, LocationId = trip.PickupLocationId!.Value, Action = TripStopAction.Pickup, EstimatedArrivedAt = planned.PickupAt };
            Add(trip.Stops, pickup, db.DispatchPlanStops);
            // mkStops(): one pickup, then one stop per department; compartments for the same department in a row share the stop.
            DispatchPlanStop? last = null; var slot = 1;
            foreach (var mission in planned.Missions)
            {
                var delivery = evaluation.Deliveries[mission.Id];
                var location = context.LocationsByNode[mission.Dest];
                if (last?.LocationId != location)
                {
                    last = new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = trip.Id, Seq = trip.Stops.Count + 1, LocationId = location, Action = TripStopAction.Drop, EstimatedArrivedAt = delivery.Done };
                    Add(trip.Stops, last, db.DispatchPlanStops);
                }
                var task = new DispatchPlanTask { Id = Guid.NewGuid(), PlanId = plan.Id, MissionId = mission.Id, PlanTripId = trip.Id, DeliveryPlanStopId = last.Id, Status = DispatchPlanTaskStatus.Assigned,
                    SlotNo = slot++, Priority = mission.Priority, EstimatedDeliveryAt = delivery.Done, LateReason = evaluation.Reasons.GetValueOrDefault(mission.Id)?.Why };
                Add(plan.Tasks, task, db.DispatchPlanTasks);
                Add(trip.Tasks, task, null);
            }
        }
        foreach (var id in evaluation.Waiting)
        {
            var delivery = evaluation.Deliveries[id];
            var reason = unassigned.Contains(id) ? "MANUALLY_UNASSIGNED" : delivery.WaitsForType is null ? "PICKUP_LOCATION_NOT_CONFIGURED" : "NO_AVAILABLE_ROBOT";
            Add(plan.Tasks, new DispatchPlanTask { Id = Guid.NewGuid(), PlanId = plan.Id, MissionId = id, Status = DispatchPlanTaskStatus.Waiting, Priority = context.Missions[id].Priority,
                WaitReason = reason, EstimatedDeliveryAt = delivery.Done, LateReason = evaluation.Reasons.GetValueOrDefault(id)?.Why }, db.DispatchPlanTasks);
        }
    }

    private static void Add<T>(ICollection<T> collection, T item, DbSet<T>? set) where T : class
    {
        collection.Add(item);
        set?.Add(item);
    }

    private async Task PublishDraftAsync(string floor, CancellationToken ct)
    {
        if (planRealtime is not null) await planRealtime.PublishDraftedAsync(floor, ct);
    }

    private async Task PublishActivityAsync(string floor, ActivityLog log, CancellationToken ct)
    {
        if (activityRealtime is not null) await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(log.Timestamp, log.Action, log.TargetObject, log.UserId), ct);
    }

    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginAsync(CancellationToken ct) => db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, ct) : null;
    private async Task<DispatchPlan?> LockDraftAsync(string floor, CancellationToken ct) => await db.DispatchPlans.FromSqlInterpolated($"SELECT p.* FROM public.\"DispatchPlans\" p JOIN public.\"Zones\" z ON z.\"Id\" = p.\"ZoneId\" WHERE p.\"Status\" = 'DRAFT'::public.dispatch_plan_status AND z.\"Code\" = {floor.Trim()} FOR UPDATE OF p")
        .Include(plan => plan.Trips).ThenInclude(trip => trip.Stops).Include(plan => plan.Trips).ThenInclude(trip => trip.Tasks).Include(plan => plan.Tasks).ThenInclude(task => task.Mission).ThenInclude(mission => mission.Item).AsSplitQuery().SingleOrDefaultAsync(ct);
    private static bool Valid(Guid userId, string floor, PlanVersion version) => userId != Guid.Empty && !string.IsNullOrWhiteSpace(floor) && version.Number > 0;
    private static string Target(DispatchPlan plan) => $"DispatchPlan:{plan.Id:D}";
    private static decimal Round(double value) => Math.Round((decimal)value, 2);
    private static int Seconds(DateTime at, DateTime now) => (int)Math.Max(0, (at - now).TotalSeconds);

    private static string BuildDispatchPayload(Guid commandId, Trip trip, Robot robot, IReadOnlyList<DispatchPlanStop> stops, IReadOnlyList<DispatchPlanTask> tasks, IReadOnlyDictionary<Guid, Location> locations,
        RobotOrderStops orderStops, RobotPaths.Leg leg, DateTime now)
    {
        var payload = new
        {
            orderId = trip.TripCode,
            commandId,
            robotId = robot.RobotCode,
            mapVersionId = trip.MapVersionId,
            issuedAt = new DateTimeOffset(now, TimeSpan.Zero),
            // contracts/mqtt.md names the delivery stop DELIVER; DROP is only the database name.
            stops = stops.Select(stop => orderStops.Stop(stop.Seq, locations[stop.LocationId].MapNodeCode, stop.Action,
                (stop.Action == TripStopAction.Pickup ? tasks : tasks.Where(task => task.DeliveryPlanStopId == stop.Id)).Select(task => task.Mission).ToList())).ToList(),
            path = leg.Path,
            returnPath = leg.ReturnPath,
            compartments = tasks.Select(task => new
            {
                slot = task.SlotNo, taskId = task.Mission.MissionCode, item = task.Mission.ItemCodeSnapshot ?? task.Mission.Item?.Code, qty = task.Mission.Quantity,
                expectedKg = task.Mission.WeightKgSnapshot
            }).ToList()
        };
        return JsonSerializer.Serialize(payload);
    }
}
