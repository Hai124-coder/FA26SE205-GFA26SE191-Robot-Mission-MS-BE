using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Tasks.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Tasks.Services;

public sealed class TaskReadService(RobotMissionDbContext db, TimeProvider? timeProvider = null) : ITaskReadService
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    public async Task<TaskListResult> GetTasksAsync(TaskListQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!IsValid(query) || !TryParseStatuses(query.Status, out var statuses)) return TaskListResult.Failure(TaskReadError.InvalidQuery);
        var floor = operatorFloor ?? Normalize(query.Floor);
        var missions = Filter(Display(), query, floor, statuses);
        var total = await missions.CountAsync(cancellationToken);
        var entities = await missions.OrderByDescending(m => m.CreatedAt).ThenBy(m => m.MissionCode).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(cancellationToken);
        var settings = await QueuePriority.LoadAsync(db, cancellationToken);
        var lateAfter = await db.LateAfterSecondsAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        return TaskListResult.Success(new PagedResponse<TaskResponse> { Items = entities.Select(m => ToTask(m, settings, lateAfter, now)).ToList(), Page = query.Page, PageSize = query.PageSize, Total = total });
    }

    public async Task<TaskQueueResult> GetQueueAsync(TaskQueueQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, true)) return TaskQueueResult.Failure(TaskReadError.InvalidQuery);
        var settings = await QueuePriority.LoadAsync(db, cancellationToken);
        var lateAfter = await db.LateAfterSecondsAsync(cancellationToken);
        var statuses = new[] { MissionStatus.Pending, MissionStatus.Rescheduled, MissionStatus.Assigned, MissionStatus.InProgress, MissionStatus.DeliveryFailed };
        var missions = Display().Where(m => statuses.Contains(m.Status));
        if ((operatorFloor ?? Normalize(query.Floor)) is { } floor) missions = missions.Where(m => m.Zone.Code == floor);
        if (Normalize(query.Type) is { } type) missions = missions.Where(m => m.MissionType.Code == type);
        var types = await db.MissionTypes.AsNoTracking().Where(value => value.Mode == MissionMode.Batch && value.IsActive)
            .OrderBy(value => value.SortOrder).ThenBy(value => value.Code).Select(value => new TaskQueueType(value.Code, value.Name)).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var rows = await missions.ToListAsync(cancellationToken);
        // Waiting missions, URGENT at the top (BR-09) and then by score; then failed deliveries, then running missions, both by release time.
        var ordered = rows.OrderBy(m => IsWaiting(m) ? 0 : m.Status == MissionStatus.DeliveryFailed ? 1 : 2)
            .ThenByDescending(m => IsWaiting(m) && m.Priority == MissionPriority.Urgent)
            .ThenByDescending(m => IsWaiting(m) ? QueuePriority.Score(m, settings, now) : 0)
            .ThenBy(m => IsWaiting(m) ? m.CreatedAt : m.Trip?.DispatchedAt ?? DateTime.MinValue)
            .ThenBy(m => m.MissionCode.Length).ThenBy(m => m.MissionCode, StringComparer.Ordinal);
        return TaskQueueResult.Success(new TaskQueueResponse(ordered.Select(m => ToTask(m, settings, lateAfter, now)).ToList(), types));
    }

    public async Task<TaskDetailResult> GetTaskAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var mission = await Display().SingleOrDefaultAsync(m => m.MissionCode == code, cancellationToken);
        if (mission is null) return TaskDetailResult.Failure(TaskReadError.NotFound);
        if (operatorFloor is not null && mission.Zone.Code != operatorFloor) return TaskDetailResult.Failure(TaskReadError.FloorForbidden);
        return TaskDetailResult.Success(ToTask(mission, await QueuePriority.LoadAsync(db, cancellationToken), await db.LateAfterSecondsAsync(cancellationToken), clock.GetUtcNow().UtcDateTime));
    }

    public async Task<TaskRequestResult> GetByRequestAsync(string requestCode, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var missions = await Display().Where(m => m.RequestCode == requestCode).ToListAsync(cancellationToken);
        if (missions.Count == 0) return TaskRequestResult.Failure(TaskReadError.NotFound);
        var visible = missions.Where(m => operatorFloor is null || m.Zone.Code == operatorFloor).ToList();
        if (visible.Count == 0) return TaskRequestResult.Failure(TaskReadError.FloorForbidden);
        var settings = await QueuePriority.LoadAsync(db, cancellationToken);
        var lateAfter = await db.LateAfterSecondsAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        return TaskRequestResult.Success(visible.OrderBy(m => m.MissionCode.Length).ThenBy(m => m.MissionCode, StringComparer.Ordinal)
            .Select(m => ToTask(m, settings, lateAfter, now)).ToList());
    }

    /// <summary>pgMHist: missions of the days that ended, failed once or were sent back to the queue, newest first.</summary>
    public async Task<TaskHistoryResult> GetHistoryAsync(TaskHistoryQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, true) || query.From > query.To) return TaskHistoryResult.Failure(TaskReadError.InvalidQuery);
        var now = clock.GetUtcNow().UtcDateTime;
        var from = query.From is { } first ? VietnamTime.StartOfDay(first) : VietnamTime.StartOfDay(now);
        var to = query.To is { } last ? VietnamTime.StartOfDay(last).AddDays(1) : DateTime.MaxValue;
        var ended = new[] { MissionStatus.Completed, MissionStatus.CompletedByHuman, MissionStatus.Cancelled, MissionStatus.DeliveryFailed, MissionStatus.Rescheduled };
        var missions = Display().Include(m => m.FromLocation).Include(m => m.MissionStatusHistories)
            .Include(m => m.Trip).ThenInclude(t => t!.TripStops).ThenInclude(stop => stop.Location).AsSplitQuery()
            .Where(m => (m.CreatedAt >= from && m.CreatedAt < to) || (m.CompletedAt >= from && m.CompletedAt < to))
            .Where(m => ended.Contains(m.Status) || m.FailCount > 0 || m.MissionStatusHistories.Any(h => h.ToStatus == MissionStatus.Rescheduled));
        if (operatorFloor is not null) missions = missions.Where(m => m.Zone.Code == operatorFloor);
        if (Normalize(query.Q) is { } text)
            missions = missions.Where(m => m.MissionCode.Contains(text) || (m.RequestCode != null && m.RequestCode.Contains(text))
                || (m.ItemCodeSnapshot != null && m.ItemCodeSnapshot.Contains(text)) || (m.ItemNameSnapshot != null && EF.Functions.ILike(m.ItemNameSnapshot, $"%{text}%")));
        var rows = await missions.ToListAsync(cancellationToken);
        var settings = await QueuePriority.LoadAsync(db, cancellationToken);
        var lateAfter = await db.LateAfterSecondsAsync(cancellationToken);
        return TaskHistoryResult.Success(rows.Select(m => ToHistory(m, settings, lateAfter, now))
            .OrderByDescending(item => item.DoneAt ?? item.CreatedAt).ThenBy(item => item.Task.MissionCode.Length).ThenBy(item => item.Task.MissionCode, StringComparer.Ordinal).ToList());
    }

    public async Task<TaskTimelineResult> GetTimelineAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var mission = await db.Missions.AsNoTracking().Include(m => m.Zone).Include(m => m.CreatedByUser).Include(m => m.Batch).Include(m => m.Schedule)
            .Include(m => m.MissionStatusHistories).Include(m => m.DeliveryAttempts).ThenInclude(a => a.Robot)
            .Include(m => m.Trip).ThenInclude(t => t!.Robot).Include(m => m.Trip).ThenInclude(t => t!.TripStops).AsSplitQuery()
            .SingleOrDefaultAsync(m => m.MissionCode == code, cancellationToken);
        if (mission is null) return TaskTimelineResult.Failure(TaskReadError.NotFound);
        if (operatorFloor is not null && mission.Zone.Code != operatorFloor) return TaskTimelineResult.Failure(TaskReadError.FloorForbidden);
        return TaskTimelineResult.Success(Timeline(mission));
    }

    private sealed record Delivery(DateTime? Released, string? Robot, int? Slot, DateTime? Arrived, DateTime? Returned, string? FailNote);

    // mTimeline: dispatch, arrival and return come from each delivery (kept attempts, then the current trip); the rest from the status history.
    private static List<TaskTimelineEvent> Timeline(Mission m)
    {
        var deliveries = m.DeliveryAttempts.OrderBy(a => a.AttemptNo)
            .Select(a => new Delivery(a.ReleasedAt, a.Robot?.RobotCode, a.SlotNo, a.ArrivedAt, a.ReturnedAt, a.FailNote)).ToList();
        if (m.Trip is { } trip && m.DeliveryAttempts.All(a => a.TripId != trip.Id))
            deliveries.Add(new Delivery(trip.DispatchedAt, trip.Robot.RobotCode, m.SlotNo,
                trip.TripStops.FirstOrDefault(stop => stop.Action == TripStopAction.Drop && stop.LocationId == m.ToLocationId)?.ArrivedAt, m.ReturnedAt, m.FailNote));
        Delivery? At(DateTime at) => deliveries.Where(d => d.Released <= at.AddSeconds(1)).MaxBy(d => d.Released) ?? deliveries.LastOrDefault();

        var events = new List<TaskTimelineEvent>
        {
            new(m.CreatedAt, "CREATED", Detail: m.CreatedByUser?.FullName, FileName: m.Batch?.FileName, ScheduleCode: m.Schedule?.ScheduleCode)
        };
        foreach (var h in m.MissionStatusHistories.Where(h => h.FromStatus != h.ToStatus).OrderBy(h => h.ChangedAt))
        {
            var delivery = At(h.ChangedAt);
            TaskTimelineEvent? item = h.ToStatus switch
            {
                MissionStatus.Assigned => new(h.ChangedAt, "ASSIGNED", delivery?.Robot, delivery?.Slot),
                MissionStatus.InProgress when h.Reason == "ROBOT_PICKUP_COMPLETED" => new(h.ChangedAt, "PICKED_UP"),
                MissionStatus.DeliveryFailed => new(h.ChangedAt, "DELIVERY_FAILED", Detail: delivery?.FailNote),
                MissionStatus.Rescheduled => new(h.ChangedAt, "RESCHEDULED"),
                MissionStatus.Completed when h.Reason == "ROBOT_COMPARTMENT_EMPTY" => new(h.ChangedAt, "COMPLETED_BY_SENSOR", Slot: m.SlotNo),
                MissionStatus.Completed => new(h.ChangedAt, "COMPLETED"),
                MissionStatus.CompletedByHuman => new(h.ChangedAt, "COMPLETED_BY_HUMAN", Detail: HumanName(h.Reason)),
                MissionStatus.Cancelled => new(h.ChangedAt, "CANCELLED", Detail: h.Reason),
                _ => null
            };
            if (item is not null) events.Add(item);
        }
        foreach (var delivery in deliveries)
        {
            if (delivery.Arrived is { } arrived) events.Add(new(arrived, "ARRIVED"));
            if (delivery.Returned is { } returned) events.Add(new(returned, "RETURNED"));
        }
        return events.DistinctBy(e => (e.Event, e.At)).OrderBy(e => e.At).ToList();
    }

    // "SC-03: Nguyễn Văn A giao tay" of IncidentCommandService.
    private static string? HumanName(string? reason)
    {
        if (reason is null) return null;
        var name = reason[(reason.IndexOf(':') + 1)..].Trim();
        return name.EndsWith(" giao tay", StringComparison.Ordinal) ? name[..^" giao tay".Length] : name;
    }

    private static TaskHistoryItem ToHistory(Mission m, QueuePrioritySettings settings, int lateAfter, DateTime now)
    {
        var history = m.MissionStatusHistories.OrderBy(h => h.ChangedAt).ToList();
        var failedAt = history.LastOrDefault(h => h.ToStatus == MissionStatus.DeliveryFailed)?.ChangedAt;
        return new TaskHistoryItem
        {
            Task = ToTask(m, settings, lateAfter, now), CreatedAt = m.CreatedAt, DoneAt = m.CompletedAt ?? failedAt,
            PickupName = m.FromLocation?.Name ?? m.Trip?.TripStops.Where(stop => stop.Action == TripStopAction.Pickup).Select(stop => stop.Location.Name).FirstOrDefault(),
            CancelReason = m.Status == MissionStatus.Cancelled ? history.LastOrDefault(h => h.ToStatus == MissionStatus.Cancelled)?.Reason : null,
            LastFailNote = failedAt is null ? null : m.FailNote, EverFailed = m.FailCount > 0 || failedAt is not null,
            FromSchedule = m.MissionType.Mode != MissionMode.Batch
        };
    }

    private IQueryable<Mission> Display() => db.Missions.AsNoTracking().Include(m => m.MissionType).Include(m => m.Zone).Include(m => m.Item)
        .Include(m => m.ToLocation).Include(m => m.Trip).ThenInclude(t => t!.Robot).Include(m => m.Trip).ThenInclude(t => t!.TripStops);

    private static IQueryable<Mission> Filter(IQueryable<Mission> query, TaskListQuery q, string? floor, IReadOnlyList<MissionStatus>? statuses)
    {
        if (floor is not null) query = query.Where(m => m.Zone.Code == floor);
        if (statuses is not null) query = query.Where(m => statuses.Contains(m.Status));
        if (Normalize(q.Type) is { } type) query = query.Where(m => m.MissionType.Code == type);
        if (Normalize(q.Department) is { } department) query = query.Where(m => m.ToLocation != null && m.ToLocation.Code == department);
        if (Normalize(q.RobotId) is { } robot) query = query.Where(m => m.Trip != null && m.Trip.Robot.RobotCode == robot);
        if (Normalize(q.RequestCode) is { } request) query = query.Where(m => m.RequestCode == request);
        if (q.ImportId is { } batch) query = query.Where(m => m.BatchId == batch);
        if (q.From is { } from) query = query.Where(m => m.CreatedAt >= VietnamTime.RangeStart(from));
        if (q.To is { } to) query = query.Where(m => m.CreatedAt < VietnamTime.RangeEnd(to));
        if (Normalize(q.Q) is { } text) query = query.Where(m => m.MissionCode.Contains(text) || (m.RequestCode != null && m.RequestCode.Contains(text)) || (m.ItemCodeSnapshot != null && m.ItemCodeSnapshot.Contains(text)) || (m.ItemNameSnapshot != null && m.ItemNameSnapshot.Contains(text)));
        return query;
    }

    private static bool IsValid(TaskListQuery q) => Validator.TryValidateObject(q, new ValidationContext(q), null, true) && (!q.From.HasValue || !q.To.HasValue || q.From <= q.To);
    private static bool IsWaiting(Mission m) => m.Status is MissionStatus.Pending or MissionStatus.Rescheduled;

    // isLate() of engine.js: some minutes of tolerance (a setting), measured at the arrival of the robot.
    private static bool IsLate(Mission m, int lateAfter, DateTime now)
    {
        if (m.DeadlineAt is not { } deadline || m.Status is MissionStatus.Cancelled or MissionStatus.DeliveryFailed) return false;
        var arrived = m.Trip?.TripStops.FirstOrDefault(stop => stop.Action == TripStopAction.Drop && stop.LocationId == m.ToLocationId)?.ArrivedAt;
        return (m.CompletedAt ?? arrived ?? now) >= deadline.AddSeconds(lateAfter);
    }

    private static TaskResponse ToTask(Mission m, QueuePrioritySettings settings, int lateAfter, DateTime now)
    {
        var waiting = IsWaiting(m);
        var failed = m.Status == MissionStatus.DeliveryFailed;
        return new TaskResponse
        {
            MissionCode = m.MissionCode, RequestCode = m.RequestCode, PartNo = m.PartNo, PartCount = m.PartCount, MissionType = m.MissionType.Code,
            MissionTypeName = m.MissionType.Name, ItemCode = m.ItemCodeSnapshot, ItemName = m.ItemNameSnapshot, Quantity = m.Quantity, Unit = m.UnitSnapshot,
            MaxQtyPerSlot = m.Item?.MaxQtyPerSlot, WeightKg = m.WeightKgSnapshot, Note = m.Note, Department = m.ToLocation?.Code,
            DepartmentName = m.ToLocation?.Name, Floor = m.Zone.Code, Priority = DatabaseNames.Of(m.Priority), DeadlineAt = m.DeadlineAt,
            DeadlineText = m.DeadlineAt is { } deadline ? VietnamTime.Due(deadline, now) : null,
            IsLate = IsLate(m, lateAfter, now), WaitedSeconds = Math.Max(0, (long)Math.Round((now - m.CreatedAt).TotalSeconds)),
            Score = waiting ? QueuePriority.Parts(m, settings, now) : null, Status = DatabaseNames.Of(m.Status),
            RobotCode = waiting ? null : m.Trip?.Robot.RobotCode, SlotNo = waiting ? null : m.SlotNo, FailNote = failed ? m.FailNote : null,
            FailCount = m.FailCount, IsOnboard = m.OnboardSince is not null,
            Actions = waiting ? ["EDIT", "CANCEL"] : failed && m.OnboardSince is null ? ["REDELIVER", "CANCEL"] : []
        };
    }
    private static bool TryParseStatuses(string? input, out IReadOnlyList<MissionStatus>? statuses)
    {
        statuses = null; if (string.IsNullOrWhiteSpace(input)) return true;
        var values = new List<MissionStatus>();
        foreach (var text in input.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (!DatabaseNames.TryParse<MissionStatus>(text, out var status)) return false; else values.Add(status);
        if (values.Count == 0) return false; statuses = values.Distinct().ToList(); return true;
    }
    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
