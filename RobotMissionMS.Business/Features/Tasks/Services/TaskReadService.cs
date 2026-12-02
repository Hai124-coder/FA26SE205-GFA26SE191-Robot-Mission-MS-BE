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
        var missions = Filter(db.Missions.AsNoTracking(), query, floor, statuses);
        var total = await missions.CountAsync(cancellationToken);
        var entities = await missions.Include(m => m.MissionType).Include(m => m.Zone).Include(m => m.ToLocation).Include(m => m.MissionStatusHistories).Include(m => m.Trip).ThenInclude(t => t!.Robot)
            .OrderByDescending(m => m.CreatedAt).ThenBy(m => m.MissionCode).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(cancellationToken);
        return TaskListResult.Success(new PagedResponse<TaskListItemResponse> { Items = entities.Select(ToListItem).ToList(), Page = query.Page, PageSize = query.PageSize, Total = total });
    }

    public async Task<TaskQueueResult> GetQueueAsync(TaskQueueQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, true)) return TaskQueueResult.Failure(TaskReadError.InvalidQuery);
        var settings = await QueuePriority.LoadAsync(db, cancellationToken);
        var statuses = new[] { MissionStatus.Pending, MissionStatus.Rescheduled, MissionStatus.Assigned, MissionStatus.InProgress, MissionStatus.DeliveryFailed };
        var missions = Display().Where(m => statuses.Contains(m.Status));
        if ((operatorFloor ?? Normalize(query.Floor)) is { } floor) missions = missions.Where(m => m.Zone.Code == floor);
        if (Normalize(query.Type) is { } type) missions = missions.Where(m => m.MissionType.Code == type);
        var types = await db.MissionTypes.AsNoTracking().Where(value => value.Mode == MissionMode.Batch && value.IsActive)
            .OrderBy(value => value.SortOrder).ThenBy(value => value.Code).Select(value => new TaskQueueType(value.Code, value.Name)).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var rows = await missions.ToListAsync(cancellationToken);
        // Waiting missions by score, then failed deliveries, then running missions, both by release time.
        var ordered = rows.OrderBy(m => IsWaiting(m) ? 0 : m.Status == MissionStatus.DeliveryFailed ? 1 : 2)
            .ThenByDescending(m => IsWaiting(m) ? QueuePriority.Score(m, settings, now) : 0)
            .ThenBy(m => IsWaiting(m) ? m.CreatedAt : m.Trip?.DispatchedAt ?? DateTime.MinValue)
            .ThenBy(m => m.MissionCode.Length).ThenBy(m => m.MissionCode, StringComparer.Ordinal);
        return TaskQueueResult.Success(new TaskQueueResponse(ordered.Select(m => ToTask(m, settings, now)).ToList(), types));
    }

    public async Task<TaskDetailResult> GetTaskAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var mission = await Display().SingleOrDefaultAsync(m => m.MissionCode == code, cancellationToken);
        if (mission is null) return TaskDetailResult.Failure(TaskReadError.NotFound);
        if (operatorFloor is not null && mission.Zone.Code != operatorFloor) return TaskDetailResult.Failure(TaskReadError.FloorForbidden);
        return TaskDetailResult.Success(ToTask(mission, await QueuePriority.LoadAsync(db, cancellationToken), clock.GetUtcNow().UtcDateTime));
    }

    public async Task<TaskRequestResult> GetByRequestAsync(string requestCode, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var missions = await Display().Where(m => m.RequestCode == requestCode).ToListAsync(cancellationToken);
        if (missions.Count == 0) return TaskRequestResult.Failure(TaskReadError.NotFound);
        var visible = missions.Where(m => operatorFloor is null || m.Zone.Code == operatorFloor).ToList();
        if (visible.Count == 0) return TaskRequestResult.Failure(TaskReadError.FloorForbidden);
        var settings = await QueuePriority.LoadAsync(db, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        return TaskRequestResult.Success(visible.OrderBy(m => m.MissionCode.Length).ThenBy(m => m.MissionCode, StringComparer.Ordinal)
            .Select(m => ToTask(m, settings, now)).ToList());
    }

    public async Task<TaskTimelineResult> GetTimelineAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var mission = await db.Missions.AsNoTracking().Include(m => m.Zone).Include(m => m.CreatedByUser).Include(m => m.MissionStatusHistories).ThenInclude(h => h.ChangedByUser)
            .SingleOrDefaultAsync(m => m.MissionCode == code, cancellationToken);
        if (mission is null) return TaskTimelineResult.Failure(TaskReadError.NotFound);
        if (operatorFloor is not null && mission.Zone.Code != operatorFloor) return TaskTimelineResult.Failure(TaskReadError.FloorForbidden);
        var items = new List<TaskTimelineItemResponse> { new() { Event = "CREATED", OccurredAt = new DateTimeOffset(mission.CreatedAt), ToStatus = Code(MissionStatus.Pending), Actor = mission.CreatedByUser?.FullName } };
        items.AddRange(mission.MissionStatusHistories.OrderBy(h => h.ChangedAt).Select(h => new TaskTimelineItemResponse { Event = "STATUS_CHANGED", OccurredAt = new DateTimeOffset(h.ChangedAt), FromStatus = h.FromStatus is null ? null : Code(h.FromStatus.Value), ToStatus = Code(h.ToStatus), Actor = h.ChangedByUser?.FullName, Reason = h.Reason }));
        return TaskTimelineResult.Success(new TaskTimelineResponse { TaskId = mission.Id, Items = items.OrderBy(x => x.OccurredAt).ToList() });
    }

    private IQueryable<Mission> Display() => db.Missions.AsNoTracking().Include(m => m.MissionType).Include(m => m.Zone).Include(m => m.Item)
        .Include(m => m.ToLocation).Include(m => m.Trip).ThenInclude(t => t!.Robot).Include(m => m.Trip).ThenInclude(t => t!.TripStops);

    private static IQueryable<Mission> Filter(IQueryable<Mission> query, TaskListQuery q, string? floor, IReadOnlyList<MissionStatus>? statuses)
    {
        if (floor is not null) query = query.Where(m => m.Zone.Code == floor);
        if (statuses is not null) query = query.Where(m => statuses.Contains(m.Status));
        if (Normalize(q.Type) is { } type) query = query.Where(m => m.MissionType.Code == type);
        if (Normalize(q.Department) is { } department) query = query.Where(m => m.ToLocation != null && m.ToLocation.Code == department);
        if (q.RobotId is { } robot) query = query.Where(m => m.Trip != null && m.Trip.RobotId == robot);
        if (Normalize(q.RequestCode) is { } request) query = query.Where(m => m.RequestCode == request);
        if (q.ImportId is { } batch) query = query.Where(m => m.BatchId == batch);
        if (q.From is { } from) query = query.Where(m => m.CreatedAt >= from);
        if (q.To is { } to) query = query.Where(m => m.CreatedAt < to.AddDays(1));
        if (Normalize(q.Q) is { } text) query = query.Where(m => m.MissionCode.Contains(text) || (m.RequestCode != null && m.RequestCode.Contains(text)) || (m.ItemCodeSnapshot != null && m.ItemCodeSnapshot.Contains(text)) || (m.ItemNameSnapshot != null && m.ItemNameSnapshot.Contains(text)));
        return query;
    }

    private static bool IsValid(TaskListQuery q) => Validator.TryValidateObject(q, new ValidationContext(q), null, true) && (!q.From.HasValue || !q.To.HasValue || q.From <= q.To);
    private static bool IsWaiting(Mission m) => m.Status is MissionStatus.Pending or MissionStatus.Rescheduled;

    // isLate() of engine.js: one minute of tolerance, measured at the arrival of the robot.
    private static bool IsLate(Mission m, DateTime now)
    {
        if (m.DeadlineAt is not { } deadline || m.Status is MissionStatus.Cancelled or MissionStatus.DeliveryFailed) return false;
        var arrived = m.Trip?.TripStops.FirstOrDefault(stop => stop.Action == TripStopAction.Drop && stop.LocationId == m.ToLocationId)?.ArrivedAt;
        return (m.CompletedAt ?? arrived ?? now) >= deadline.AddMinutes(1);
    }

    private static TaskResponse ToTask(Mission m, QueuePrioritySettings settings, DateTime now)
    {
        var waiting = IsWaiting(m);
        var failed = m.Status == MissionStatus.DeliveryFailed;
        return new TaskResponse
        {
            MissionCode = m.MissionCode, RequestCode = m.RequestCode, PartNo = m.PartNo, PartCount = m.PartCount, MissionType = m.MissionType.Code,
            MissionTypeName = m.MissionType.Name, ItemCode = m.ItemCodeSnapshot, ItemName = m.ItemNameSnapshot, Quantity = m.Quantity, Unit = m.UnitSnapshot,
            MaxQtyPerSlot = m.Item?.MaxQtyPerSlot, WeightKg = m.WeightKgSnapshot, Note = m.Note, Department = m.ToLocation?.Code,
            DepartmentName = m.ToLocation?.Name, Floor = m.Zone.Code, Priority = DatabaseNames.Of(m.Priority), DeadlineAt = m.DeadlineAt,
            IsLate = IsLate(m, now), WaitedSeconds = Math.Max(0, (long)Math.Round((now - m.CreatedAt).TotalSeconds)),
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
    private static TaskListItemResponse ToListItem(Mission m) => new() { Id = m.Id, MissionCode = m.MissionCode, RequestCode = m.RequestCode, Status = Code(m.Status), Priority = Code(m.Priority), MissionType = m.MissionType.Code, Floor = m.Zone.Code, Department = m.ToLocation?.Code, ItemCode = m.ItemCodeSnapshot, ItemName = m.ItemNameSnapshot, Quantity = m.Quantity, CreatedAt = new DateTimeOffset(m.CreatedAt), DeadlineAt = Offset(m.DeadlineAt), CompletedAt = Offset(m.CompletedAt), FailCount = m.MissionStatusHistories.Count(history => history.ToStatus == MissionStatus.DeliveryFailed), RobotCode = m.Trip?.Robot?.RobotCode, TripCode = m.Trip?.TripCode };
    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static DateTimeOffset? Offset(DateTime? value) => value is null ? null : new DateTimeOffset(value.Value);
    private static string Code<T>(T value) where T : struct, Enum => DatabaseNames.Of(value);
}
