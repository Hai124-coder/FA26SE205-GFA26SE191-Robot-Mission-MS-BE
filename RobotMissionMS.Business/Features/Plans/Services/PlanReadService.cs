using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

public sealed class PlanReadService(RobotMissionDbContext db, TimeProvider? timeProvider = null) : IPlanReadService
{
    private const int FinishedTrips = 50;
    private const string StopKey = "Pickup.LoadingSeconds", GraceKey = "Scheduler.GraceSeconds";
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<PlanReadResult<PlanDetailResponse?>> GetCurrentAsync(PlanCurrentQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Valid(query)) return PlanReadResult<PlanDetailResponse?>.Failure(PlanReadError.InvalidQuery);
        var floor = operatorFloor ?? Text(query.Floor);
        // Supervisor and Administrator without a floor: no draft to show, as in the mock.
        if (floor is null) return PlanReadResult<PlanDetailResponse?>.Success(null);
        var plan = await LoadPlans().Where(value => value.Status == DispatchPlanStatus.Draft && value.Zone.Code == floor).SingleOrDefaultAsync(cancellationToken);
        return PlanReadResult<PlanDetailResponse?>.Success(plan is null ? null : await ToDetailAsync(plan, cancellationToken));
    }

    public async Task<PlanReadResult<PagedResponse<PlanSummaryResponse>>> GetPlansAsync(PlanListQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Valid(query) || !TryPlanStatuses(query.Status, out var statuses)) return PlanReadResult<PagedResponse<PlanSummaryResponse>>.Failure(PlanReadError.InvalidQuery);
        var floor = operatorFloor ?? Text(query.Floor);
        var plans = db.DispatchPlans.AsNoTracking().Include(value => value.Zone).Include(value => value.Trips).Include(value => value.Tasks).Include(value => value.ReleasedByUser).AsQueryable();
        if (floor is not null) plans = plans.Where(value => value.Zone.Code == floor);
        if (statuses is not null) plans = plans.Where(value => statuses.Contains(value.Status));
        if (query.From is { } from) plans = plans.Where(value => value.CreatedAt >= VietnamTime.RangeStart(from));
        if (query.To is { } to) plans = plans.Where(value => value.CreatedAt < VietnamTime.RangeEnd(to));
        var total = await plans.CountAsync(cancellationToken);
        var items = await plans.OrderByDescending(value => value.ReleasedAt ?? value.CreatedAt).ThenBy(value => value.Id).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(cancellationToken);
        var results = await ResultsAsync(items.Where(value => value.Status == DispatchPlanStatus.Released).Select(value => value.Id).ToList(), cancellationToken);
        return PlanReadResult<PagedResponse<PlanSummaryResponse>>.Success(new PagedResponse<PlanSummaryResponse>
        {
            Items = items.Select(value => Summary(value, results.GetValueOrDefault(value.Id))).ToList(), Page = query.Page, PageSize = query.PageSize, Total = total
        });
    }

    public async Task<PlanReadResult<PlanDetailResponse>> GetPlanAsync(Guid id, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var plan = await LoadPlans().SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (plan is null) return PlanReadResult<PlanDetailResponse>.Failure(PlanReadError.NotFound);
        if (operatorFloor is not null && plan.Zone.Code != operatorFloor) return PlanReadResult<PlanDetailResponse>.Failure(PlanReadError.FloorForbidden);
        return PlanReadResult<PlanDetailResponse>.Success(await ToDetailAsync(plan, cancellationToken));
    }

    /// <summary>SC-22: a released plan by its code with the missions it sent, in the order they were created.</summary>
    public async Task<PlanReadResult<PlanBatchDetail>> GetBatchAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var plan = await db.DispatchPlans.AsNoTracking().Include(value => value.Zone).Include(value => value.Trips).Include(value => value.Tasks).Include(value => value.ReleasedByUser)
            .SingleOrDefaultAsync(value => value.PlanCode == code.Trim(), cancellationToken);
        if (plan is null) return PlanReadResult<PlanBatchDetail>.Failure(PlanReadError.NotFound);
        if (operatorFloor is not null && plan.Zone.Code != operatorFloor) return PlanReadResult<PlanBatchDetail>.Failure(PlanReadError.FloorForbidden);
        var results = plan.Status == DispatchPlanStatus.Released ? await ResultsAsync([plan.Id], cancellationToken) : [];
        var tasks = await db.DispatchPlanTasks.AsNoTracking().Where(task => task.PlanId == plan.Id && task.Status == DispatchPlanTaskStatus.Assigned)
            .OrderBy(task => task.Mission.CreatedAt).ThenBy(task => task.Mission.MissionCode)
            .Select(task => new PlanBatchTask(task.Mission.MissionCode, task.Mission.ToLocation == null ? null : task.Mission.ToLocation.Name, task.Mission.Priority,
                task.Mission.Trip == null ? null : task.Mission.Trip.Robot.RobotCode, task.Mission.Status, task.Mission.OnboardSince != null, task.Mission.FailNote))
            .ToListAsync(cancellationToken);
        return PlanReadResult<PlanBatchDetail>.Success(new PlanBatchDetail(Summary(plan, results.GetValueOrDefault(plan.Id)), tasks));
    }

    public async Task<PlanReadResult<PagedResponse<TripListItemResponse>>> GetTripsAsync(TripListQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Valid(query) || !TryTripStatuses(query.Status, out var statuses) || !TryEnums<TripKind>(query.Kind, out var kinds)) return PlanReadResult<PagedResponse<TripListItemResponse>>.Failure(PlanReadError.InvalidQuery);
        var trips = Filter(db.Trips.AsNoTracking().Include(value => value.Zone).Include(value => value.Robot).Include(value => value.Missions), query, operatorFloor, statuses, kinds);
        var total = await trips.CountAsync(cancellationToken);
        var items = await trips.OrderByDescending(value => value.CreatedAt).ThenBy(value => value.TripCode).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(cancellationToken);
        var tripIds = items.Select(value => value.Id).ToList();
        var dispatches = await db.RobotCommandOutbox.AsNoTracking()
            .Where(value => value.TripId.HasValue && tripIds.Contains(value.TripId.Value) && value.CommandType == "DISPATCH_TRIP")
            .ToDictionaryAsync(value => value.TripId!.Value, cancellationToken);
        return PlanReadResult<PagedResponse<TripListItemResponse>>.Success(new PagedResponse<TripListItemResponse> { Items = items.Select(value => ToTripItem(value, dispatches.GetValueOrDefault(value.Id))).ToList(), Page = query.Page, PageSize = query.PageSize, Total = total });
    }

    public async Task<PlanReadResult<TripBoardResponse>> GetTripBoardAsync(TripListQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Valid(query) || !TryTripStatuses(query.Status, out var statuses) || !TryEnums<TripKind>(query.Kind, out var kinds)) return PlanReadResult<TripBoardResponse>.Failure(PlanReadError.InvalidQuery);
        var trips = Filter(db.Trips.AsNoTracking(), query, operatorFloor, statuses, kinds);
        var active = await trips.Where(value => value.Status == TripStatus.Dispatched || value.Status == TripStatus.InProgress).AsSplitQuery()
            .Include(value => value.Robot).ThenInclude(value => value.RobotType).Include(value => value.TripStops).ThenInclude(value => value.Location)
            .Include(value => value.Missions).ThenInclude(value => value.Item)
            .OrderBy(value => value.DispatchedAt).ThenBy(value => value.TripCode).ToListAsync(cancellationToken);
        var planIds = active.Where(value => value.PlanId is not null).Select(value => value.PlanId!.Value).Distinct().ToList();
        var estimates = (await db.DispatchPlanStops.AsNoTracking().Where(stop => planIds.Contains(stop.PlanTrip.PlanId))
                .Select(stop => new { stop.PlanTrip.PlanId, stop.PlanTrip.RobotId, stop.Seq, stop.EstimatedArrivedAt, stop.PlanTrip.EstimatedStartAt }).ToListAsync(cancellationToken))
            .ToDictionary(stop => (stop.PlanId, stop.RobotId, stop.Seq), stop => (stop.EstimatedArrivedAt, stop.EstimatedStartAt));
        var finished = await trips.Where(value => value.Status == TripStatus.Completed || value.Status == TripStatus.Aborted)
            .OrderByDescending(value => value.CompletedAt ?? value.CreatedAt).Take(FinishedTrips)
            .Select(value => new { value.TripCode, value.Robot.RobotCode, value.Kind, value.Status, Start = value.DispatchedAt ?? value.StartedAt, value.CompletedAt, Stops = value.TripStops.Count })
            .ToListAsync(cancellationToken);
        return PlanReadResult<TripBoardResponse>.Success(new TripBoardResponse
        {
            // The plan estimated from the moment it was made; the trip started when it was released.
            Active = active.Select(trip => ToBoardItem(trip, seq => trip.PlanId is { } planId && estimates.TryGetValue((planId, trip.RobotId, seq), out var at)
                && at.EstimatedArrivedAt is { } arrive && at.EstimatedStartAt is { } start && trip.DispatchedAt is { } sent ? arrive + (sent - start) : null)).ToList(),
            Finished = finished.Select(value => new TripBoardFinishedResponse
            {
                TripCode = value.TripCode, RobotCode = value.RobotCode, Kind = Code(value.Kind), Status = Code(value.Status),
                StartedAt = Offset(value.Start), CompletedAt = Offset(value.CompletedAt), StopCount = value.Stops
            }).ToList()
        });
    }

    public async Task<PlanReadResult<TripDetailResponse>> GetTripAsync(Guid id, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var trip = await db.Trips.AsNoTracking().AsSplitQuery().Include(value => value.Zone).Include(value => value.Robot).ThenInclude(value => value.RobotType)
            .Include(value => value.TripStops).ThenInclude(value => value.Location).Include(value => value.Missions).ThenInclude(value => value.MissionType).Include(value => value.Missions).ThenInclude(value => value.ToLocation)
            .SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (trip is null) return PlanReadResult<TripDetailResponse>.Failure(PlanReadError.NotFound);
        if (operatorFloor is not null && trip.Zone.Code != operatorFloor) return PlanReadResult<TripDetailResponse>.Failure(PlanReadError.FloorForbidden);
        var dispatch = await db.RobotCommandOutbox.AsNoTracking().SingleOrDefaultAsync(value => value.TripId == trip.Id && value.CommandType == "DISPATCH_TRIP", cancellationToken);
        return PlanReadResult<TripDetailResponse>.Success(new TripDetailResponse
        {
            Id = trip.Id, TripCode = trip.TripCode, Status = Code(trip.Status), Floor = trip.Zone.Code, RobotId = trip.RobotId, RobotCode = trip.Robot.RobotCode,
            CreatedAt = Offset(trip.CreatedAt), DispatchedAt = Offset(trip.DispatchedAt), StartedAt = Offset(trip.StartedAt), CompletedAt = Offset(trip.CompletedAt), TaskCount = trip.Missions.Count,
            Dispatch = ToDispatchStatus(dispatch),
            CurrentStop = ToCurrentStop(trip.TripStops),
            Stops = trip.TripStops.OrderBy(value => value.Seq).Select(value => new TripStopResponse { Id = value.Id, Sequence = value.Seq, Location = value.Location.Code, Action = Code(value.Action), Status = Code(value.Status), ArrivedAt = Offset(value.ArrivedAt), DepartedAt = Offset(value.DepartedAt) }).ToList(),
            Tasks = trip.Missions.OrderBy(value => value.SlotNo).ThenBy(value => value.MissionCode).Select(value => new TripTaskResponse { MissionId = value.Id, MissionCode = value.MissionCode, Status = Code(value.Status), MissionType = value.MissionType.Code, SlotNo = value.SlotNo, CompartmentStatus = CompartmentStatus(value.Status), Department = value.ToLocation?.Code, PickedUpAt = Offset(value.PickedUpAt), CompletedAt = Offset(value.CompletedAt) }).ToList()
        });
    }

    private IQueryable<Trip> Filter(IQueryable<Trip> trips, TripListQuery query, string? operatorFloor, IReadOnlyList<TripStatus>? statuses, IReadOnlyList<TripKind>? kinds)
    {
        var floor = operatorFloor ?? Text(query.Floor);
        if (floor is not null) trips = trips.Where(value => value.Zone.Code == floor);
        if (statuses is not null) trips = trips.Where(value => statuses.Contains(value.Status));
        if (kinds is not null) trips = trips.Where(value => kinds.Contains(value.Kind));
        if (Text(query.RobotId) is { } robot) trips = Guid.TryParse(robot, out var robotId) ? trips.Where(value => value.RobotId == robotId) : trips.Where(value => value.Robot.RobotCode == robot);
        if (query.From is { } from) trips = trips.Where(value => value.CreatedAt >= VietnamTime.RangeStart(from));
        if (query.To is { } to) trips = trips.Where(value => value.CreatedAt < VietnamTime.RangeEnd(to));
        return trips;
    }

    private IQueryable<DispatchPlan> LoadPlans() => db.DispatchPlans.AsNoTracking().AsSplitQuery().Include(value => value.Zone).Include(value => value.ReleasedByUser)
        .Include(value => value.Trips).ThenInclude(value => value.Robot).ThenInclude(value => value.RobotType)
        .Include(value => value.Trips).ThenInclude(value => value.Robot).ThenInclude(value => value.HomeChargingStation!).ThenInclude(value => value.Location)
        .Include(value => value.Trips).ThenInclude(value => value.PickupLocation)
        .Include(value => value.Trips).ThenInclude(value => value.Stops).ThenInclude(value => value.Location)
        .Include(value => value.Tasks).ThenInclude(value => value.Mission).ThenInclude(value => value.ToLocation)
        .Include(value => value.Tasks).ThenInclude(value => value.Mission).ThenInclude(value => value.MissionType)
        .Include(value => value.Tasks).ThenInclude(value => value.Mission).ThenInclude(value => value.Item)
        .Include(value => value.Tasks).ThenInclude(value => value.PlanTrip).ThenInclude(value => value!.Robot)
        .Include(value => value.Tasks).ThenInclude(value => value.DeliveryPlanStop);

    private async Task<PlanDetailResponse> ToDetailAsync(DispatchPlan plan, CancellationToken ct)
    {
        var results = plan.Status == DispatchPlanStatus.Released ? await ResultsAsync([plan.Id], ct) : [];
        var detail = Summary(plan, results.GetValueOrDefault(plan.Id));
        var timing = await db.SystemSettings.AsNoTracking().Where(setting => setting.Key == StopKey || setting.Key == GraceKey).ToDictionaryAsync(setting => setting.Key, setting => setting.Value, ct);
        var grace = int.TryParse(timing.GetValueOrDefault(GraceKey), out var graceSeconds) ? graceSeconds : 60;
        var robots = await db.Robots.AsNoTracking().Where(robot => robot.ZoneId == plan.ZoneId && robot.DecommissionedAt == null)
            .OrderBy(robot => robot.RobotType.SortOrder).ThenBy(robot => robot.RobotCode)
            .Select(robot => new { robot.Id, robot.RobotCode, robot.RobotTypeId, robot.RobotType.TypeCode, robot.Battery, robot.State }).ToListAsync(ct);
        var candidates = robots.Where(robot => plan.CandidateRobotIds.Contains(robot.Id)).ToList();
        IReadOnlyList<string> Targets(Guid typeId, Guid? except) => candidates.Where(robot => robot.RobotTypeId == typeId && robot.Id != except).Select(robot => robot.RobotCode).ToList();

        PlanTaskResponse Task(DispatchPlanTask value)
        {
            var mission = value.Mission;
            var late = mission.DeadlineAt is { } due && value.EstimatedDeliveryAt is { } done && done >= due.AddSeconds(grace);
            return new PlanTaskResponse
            {
                Id = value.Id, MissionId = value.MissionId, MissionCode = mission.MissionCode, Status = Code(value.Status), Priority = Code(mission.Priority),
                DepartmentName = mission.ToLocation?.Name, DeadlineAt = Offset(mission.DeadlineAt),
                DeadlineText = mission.DeadlineAt is { } when ? VietnamTime.Due(when, clock.GetUtcNow().UtcDateTime) : null, RobotCode = value.PlanTrip?.Robot.RobotCode, SlotNo = value.SlotNo,
                DeliveryStopSequence = value.DeliveryPlanStop?.Seq, EstimatedDeliveryAt = Offset(value.EstimatedDeliveryAt), WaitReason = value.WaitReason, LateReason = value.LateReason,
                LateMinutes = value.LateReason is not null && mission.DeadlineAt is { } deadline && value.EstimatedDeliveryAt is { } at ? (int)Math.Ceiling((at - deadline).TotalMinutes) : null,
                Note = mission.Note, ItemName = mission.ItemNameSnapshot ?? mission.Item?.Name, Quantity = mission.Quantity, Unit = mission.UnitSnapshot ?? mission.Item?.Unit,
                WeightKg = mission.WeightKgSnapshot ?? 0,
                Due = mission.DeadlineAt is { } dl && value.EstimatedDeliveryAt is { } eta
                    ? new PlanDueResponse(late, late ? (int)Math.Ceiling((eta - dl).TotalMinutes) : (int)Math.Max(0, Math.Floor((dl - eta).TotalMinutes))) : null,
                Targets = value.Status == DispatchPlanTaskStatus.Waiting ? Targets(mission.MissionType.RobotTypeId, null) : []
            };
        }

        var tasks = plan.Tasks.OrderBy(value => value.Status).ThenBy(value => value.PlanTrip?.Seq).ThenBy(value => value.SlotNo).ThenByDescending(value => value.Mission.Priority).ThenBy(value => value.Mission.DeadlineAt ?? DateTime.MaxValue).ThenBy(value => value.Mission.MissionCode).Select(Task).ToList();
        var batteries = robots.ToDictionary(robot => robot.Id, robot => robot.Battery);
        // busy of planDto: robots that are not free but have missions of their type in the draft. Only then the planner is needed for the time they are free.
        var types = plan.Tasks.Select(task => task.Mission.MissionType.RobotTypeId).ToHashSet();
        var busy = plan.Status == DispatchPlanStatus.Draft ? robots.Where(robot => robot.State != RobotState.Available && types.Contains(robot.RobotTypeId)).ToList() : [];
        var context = busy.Count > 0 ? await PlanningContext.LoadAsync(db, plan.Zone, clock.GetUtcNow().UtcDateTime, ct) : null;
        return new PlanDetailResponse
        {
            Id = detail.Id, PlanCode = detail.PlanCode, Floor = detail.Floor, Status = detail.Status, Source = detail.Source, Reason = detail.Reason, CreatedAt = detail.CreatedAt,
            ReleasedAt = detail.ReleasedAt, ReleasedBy = detail.ReleasedBy, ManualEditCount = detail.ManualEditCount, Version = detail.Version, TripCount = detail.TripCount,
            AssignedTaskCount = detail.AssignedTaskCount, WaitingTaskCount = detail.WaitingTaskCount, EstimatedLateTaskCount = detail.EstimatedLateTaskCount,
            BaselineLateTaskCount = detail.BaselineLateTaskCount, LateMinutes = detail.LateMinutes, BaselineLateMinutes = detail.BaselineLateMinutes,
            EstimatedDistanceM = detail.EstimatedDistanceM, BaselineDistanceM = detail.BaselineDistanceM, EstimatedDurationSec = detail.EstimatedDurationSec,
            BaselineDurationSec = detail.BaselineDurationSec, FinishAt = detail.FinishAt, BaselineFinishAt = detail.BaselineFinishAt, Result = detail.Result,
            StopSeconds = int.TryParse(timing.GetValueOrDefault(StopKey), out var stopSeconds) ? stopSeconds : 0, GraceSeconds = grace,
            Trips = plan.Trips.OrderBy(value => value.Seq).Select(value => new PlanTripResponse
            {
                Id = value.Id, Sequence = value.Seq, RobotId = value.RobotId, RobotCode = value.Robot.RobotCode, RobotType = value.Robot.RobotType.TypeCode,
                Battery = batteries.GetValueOrDefault(value.RobotId), Slots = value.Robot.RobotType.Slots, PayloadKg = value.Robot.RobotType.MaxPayloadKg,
                WeightKg = plan.Tasks.Where(task => task.PlanTripId == value.Id && task.Status == DispatchPlanTaskStatus.Assigned).Sum(task => task.Mission.WeightKgSnapshot ?? 0),
                HomeName = value.Robot.HomeChargingStation?.Location.Name, PickupName = value.PickupLocation?.Name, MoveTargets = Targets(value.Robot.RobotTypeId, value.RobotId),
                PickupLocation = value.PickupLocation?.Code, EstimatedStartAt = Offset(value.EstimatedStartAt), EstimatedEndAt = Offset(value.EstimatedEndAt), EstimatedDistanceM = value.EstimatedDistanceM,
                Stops = value.Stops.OrderBy(stop => stop.Seq).Select(stop => new PlanStopResponse { Id = stop.Id, Sequence = stop.Seq, Location = stop.Location.Code, Action = Code(stop.Action), EstimatedArrivedAt = Offset(stop.EstimatedArrivedAt), EstimatedDepartedAt = Offset(stop.EstimatedDepartedAt), CumulativeDistanceM = stop.CumulativeDistanceM }).ToList()
            }).ToList(),
            Tasks = tasks,
            Busy = busy.Select(robot => new PlanBusyRobotResponse
            {
                RobotCode = robot.RobotCode, RobotType = robot.TypeCode, AvailableAt = Offset(context?.Robots.FirstOrDefault(value => value.Id == robot.Id)?.AvailableAt)
            }).ToList()
        };
    }

    /// <summary>Result of released plans, from the current state of their missions (batch result of engine.js).</summary>
    private async Task<Dictionary<Guid, string>> ResultsAsync(IReadOnlyCollection<Guid> planIds, CancellationToken ct)
    {
        if (planIds.Count == 0) return [];
        var running = await db.Trips.AsNoTracking().Where(trip => trip.PlanId != null && planIds.Contains(trip.PlanId.Value)
                && (trip.Status == TripStatus.Planned || trip.Status == TripStatus.Dispatched || trip.Status == TripStatus.InProgress))
            .Select(trip => trip.PlanId!.Value).Distinct().ToListAsync(ct);
        var missions = await db.DispatchPlanTasks.AsNoTracking().Where(task => planIds.Contains(task.PlanId) && task.Status == DispatchPlanTaskStatus.Assigned)
            .Select(task => new { task.PlanId, task.Mission.Status }).ToListAsync(ct);
        return planIds.ToDictionary(id => id, id =>
        {
            if (running.Contains(id)) return "Đang chạy";
            var mine = missions.Where(value => value.PlanId == id).ToList();
            var (byRobot, byHuman, failed) = (Count(MissionStatus.Completed), Count(MissionStatus.CompletedByHuman), Count(MissionStatus.DeliveryFailed));
            return $"{byRobot + byHuman}/{mine.Count} hoàn thành" + (byHuman > 0 ? $" · {byHuman} người giao tay" : string.Empty) + (failed > 0 ? $" · {failed} không thành công" : string.Empty);

            int Count(MissionStatus status) => mine.Count(value => value.Status == status);
        });
    }

    private static PlanSummaryResponse Summary(DispatchPlan plan, string? result) => new()
    {
        Id = plan.Id, PlanCode = plan.PlanCode, Floor = plan.Zone.Code, Status = Code(plan.Status), Source = Code(plan.Source), Reason = plan.Reason, CreatedAt = Offset(plan.CreatedAt),
        ReleasedAt = Offset(plan.ReleasedAt), ReleasedBy = plan.ReleasedByUser?.FullName ?? plan.ReleasedByUser?.Username, ManualEditCount = plan.ManualEditCount, Version = plan.Version,
        TripCount = plan.Trips.Count, AssignedTaskCount = plan.Tasks.Count(value => value.Status == DispatchPlanTaskStatus.Assigned), WaitingTaskCount = plan.Tasks.Count(value => value.Status == DispatchPlanTaskStatus.Waiting),
        EstimatedLateTaskCount = plan.Tasks.Count(value => value.LateReason is not null), BaselineLateTaskCount = plan.BaselineLateCount ?? 0,
        LateMinutes = plan.LateMinutes, BaselineLateMinutes = plan.BaselineLateMinutes,
        EstimatedDistanceM = plan.EstimatedDistanceM, BaselineDistanceM = plan.BaselineDistanceM, EstimatedDurationSec = plan.EstimatedDurationSec, BaselineDurationSec = plan.BaselineDurationSec,
        FinishAt = Offset(Finish(plan)), BaselineFinishAt = Offset(Finish(plan)?.AddSeconds(plan.BaselineDurationSec - plan.EstimatedDurationSec ?? 0)), Result = result
    };

    /// <summary>Read from the trips: the durations count from the last change of the draft, not from its creation.</summary>
    private static DateTime? Finish(DispatchPlan plan) =>
        plan.Trips.Max(trip => trip.EstimatedEndAt) ?? (plan.EstimatedDurationSec is { } seconds ? plan.CreatedAt.AddSeconds(seconds) : null);

    private static TripBoardItemResponse ToBoardItem(Trip trip, Func<int, DateTime?> estimate)
    {
        var stops = trip.TripStops.OrderBy(value => value.Seq).ToList();
        var pickedUp = stops.FirstOrDefault(value => value.Action == TripStopAction.Pickup) is { Status: TripStopStatus.Done or TripStopStatus.Skipped };
        return new TripBoardItemResponse
        {
            Id = trip.Id, TripCode = trip.TripCode, Kind = Code(trip.Kind), RobotCode = trip.Robot.RobotCode, Status = Code(trip.Status), Slots = trip.Robot.RobotType.Slots,
            StartedAt = Offset(trip.DispatchedAt ?? trip.StartedAt), PickedUp = pickedUp, OnboardKg = trip.Missions.Where(value => value.OnboardSince is not null).Sum(value => value.WeightKgSnapshot ?? 0),
            Stops = stops.Select(stop => new TripBoardStopResponse
            {
                Sequence = stop.Seq, Action = Code(stop.Action), LocationName = stop.Location.Name, Done = stop.Status is TripStopStatus.Done or TripStopStatus.Skipped,
                DoneAt = Offset(stop.DepartedAt), EstimatedAt = Offset(estimate(stop.Seq)), WaitDeadlineAt = Offset(stop.WaitDeadlineAt),
                MissionCodes = stop.Action == TripStopAction.Pickup ? []
                    : stop.Action == TripStopAction.Return
                    ? trip.Missions.Where(mission => mission.Status == MissionStatus.DeliveryFailed && (mission.OnboardSince is not null || mission.ReturnedAt is not null))
                        .OrderBy(mission => mission.SlotNo).Select(mission => mission.MissionCode).ToList()
                    : trip.Missions.Where(mission => mission.ToLocationId == stop.LocationId).OrderBy(mission => mission.SlotNo).Select(mission => mission.MissionCode).ToList()
            }).ToList(),
            Missions = trip.Missions.OrderBy(value => value.SlotNo).Select(value => new TripBoardMissionResponse
            {
                MissionCode = value.MissionCode, Status = Code(value.Status), SlotNo = value.SlotNo, ItemName = value.ItemNameSnapshot ?? value.Item?.Name,
                Quantity = value.Quantity, Unit = value.UnitSnapshot ?? value.Item?.Unit, Onboard = value.OnboardSince is not null
            }).ToList()
        };
    }

    private static TripListItemResponse ToTripItem(Trip trip, RobotCommandOutbox? dispatch) => new() { Id = trip.Id, TripCode = trip.TripCode, Status = Code(trip.Status), Floor = trip.Zone.Code, RobotId = trip.RobotId, RobotCode = trip.Robot.RobotCode, CreatedAt = Offset(trip.CreatedAt), DispatchedAt = Offset(trip.DispatchedAt), StartedAt = Offset(trip.StartedAt), CompletedAt = Offset(trip.CompletedAt), TaskCount = trip.Missions.Count, Dispatch = ToDispatchStatus(dispatch) };
    private static TripDispatchStatusResponse? ToDispatchStatus(RobotCommandOutbox? dispatch) => dispatch is null ? null : new() { Status = Code(dispatch.Status), AttemptCount = dispatch.AttemptCount, NextAttemptAt = Offset(dispatch.NextAttemptAt), SentAt = Offset(dispatch.SentAt), UpdatedAt = Offset(dispatch.UpdatedAt) };
    private static TripCurrentStopResponse? ToCurrentStop(IEnumerable<TripStop> stops)
    {
        var stop = stops.OrderBy(value => value.Seq).FirstOrDefault(value => value.Status != TripStopStatus.Done);
        return stop is null ? null : new TripCurrentStopResponse { Sequence = stop.Seq, Location = stop.Location.Code, Action = Code(stop.Action), Status = Code(stop.Status) };
    }
    private static string? CompartmentStatus(MissionStatus status) => status switch
    {
        MissionStatus.Assigned => "WAITING_FOR_PICKUP",
        MissionStatus.InProgress => "ONBOARD",
        MissionStatus.Completed => "EMPTY",
        _ => null
    };
    private static bool Valid(object query) => Validator.TryValidateObject(query, new ValidationContext(query), null, true) && query switch { PlanListQuery value => !value.From.HasValue || !value.To.HasValue || value.From <= value.To, TripListQuery value => !value.From.HasValue || !value.To.HasValue || value.From <= value.To, _ => true };
    private static bool TryPlanStatuses(string? input, out IReadOnlyList<DispatchPlanStatus>? statuses) => TryEnums(input, out statuses);
    private static bool TryTripStatuses(string? input, out IReadOnlyList<TripStatus>? statuses) => TryEnums(input, out statuses);
    private static bool TryEnums<T>(string? input, out IReadOnlyList<T>? values) where T : struct, Enum
    {
        values = null; if (string.IsNullOrWhiteSpace(input)) return true;
        var result = new List<T>();
        foreach (var text in input.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (!DatabaseNames.TryParse<T>(text, out var value)) return false; else result.Add(value);
        if (result.Count == 0) return false; values = result.Distinct().ToList(); return true;
    }
    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static DateTimeOffset Offset(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static DateTimeOffset? Offset(DateTime? value) => value is null ? null : Offset(value.Value);
    private static string Code<T>(T value) where T : struct, Enum => DatabaseNames.Of(value);
}
