using System.Data;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.Business.Features.Tasks.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Tasks.Services;

/// <summary>Rules and their order follow the frontend mock (tasks.js).</summary>
public sealed class TaskCommandService(RobotMissionDbContext db, IPlanCommandService plans, TimeProvider clock,
    IMissionRealtimePublisher? realtime = null, IActivityRealtimePublisher? activityRealtime = null) : ITaskCommandService
{
    private const int MaxReasonLength = 1000;

    public Task<TaskCommandResult> UpdateAsync(string code, Guid userId, string floor, UpdateTaskRequest request, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => UpdateOnceAsync(code, userId, floor, request, cancellationToken), cancellationToken);

    private async Task<TaskCommandResult> UpdateOnceAsync(string code, Guid userId, string floor, UpdateTaskRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, cancellationToken);
        var mission = await LockMissionAsync(code, cancellationToken);
        if (Access(mission, floor) is { } denied) return TaskCommandResult.Failure(denied);
        if (!IsWaiting(mission!)) return TaskCommandResult.Failure(TaskCommandError.NotPending);

        var now = clock.GetUtcNow().UtcDateTime;
        var changed = false;
        if (mission!.Item is { } item)
        {
            if (!RequestRowRules.TryParseQuantity(ClientText.Clean(request.Quantity), out var quantity) || quantity < 1 || quantity > item.MaxQtyPerSlot)
                return new TaskCommandResult(false, TaskCommandError.QuantityInvalid, item.MaxQtyPerSlot, mission.UnitSnapshot ?? item.Unit);
            if (quantity != mission.Quantity)
            {
                mission.Quantity = (int)quantity;
                mission.WeightKgSnapshot = quantity * mission.KgPerUnitSnapshot;
                changed = true;
            }
        }
        if (!RequestRowRules.TryParsePriority(request.Priority, out var priority)) return TaskCommandResult.Failure(TaskCommandError.PriorityInvalid);
        if (!TryDeadline(request.Deadline, mission.DeadlineAt, now, out var deadline, out var deadlineError)) return TaskCommandResult.Failure(deadlineError);
        var note = ClientText.Clean(request.Note);
        if (note.Length > RequestRowRules.MaxNoteLength) return TaskCommandResult.Failure(TaskCommandError.NoteTooLong);
        changed |= priority != mission.Priority || deadline != mission.DeadlineAt || note != (mission.Note ?? string.Empty);
        if (!changed) return new TaskCommandResult(false);

        mission.Priority = priority;
        mission.DeadlineAt = deadline;
        mission.Note = note.Length > 0 ? note : null;
        mission.Version++;
        db.ActivityLogs.Add(Log("TASK_UPDATED", mission, userId, now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // After the commit: the new draft may ask the AI over HTTP, which must not hold the lock on the mission.
        await plans.RefreshDraftAsync(userId, floor, "Lập lại vì có nhiệm vụ vừa sửa", null, cancellationToken);
        await PublishAsync(mission, "TASK_UPDATED", userId, now, null, cancellationToken);
        return new TaskCommandResult(true);
    }

    public Task<TaskCommandResult> CancelAsync(string code, Guid userId, string floor, CancelTaskRequest request, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => CancelOnceAsync(code, userId, floor, request, cancellationToken), cancellationToken);

    private async Task<TaskCommandResult> CancelOnceAsync(string code, Guid userId, string floor, CancelTaskRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, cancellationToken);
        var mission = await LockMissionAsync(code, cancellationToken);
        if (Access(mission, floor) is { } denied) return TaskCommandResult.Failure(denied);
        if (!(IsWaiting(mission!) || mission!.Status == MissionStatus.DeliveryFailed) || mission!.OnboardSince is not null)
            return TaskCommandResult.Failure(TaskCommandError.NotCancellable);

        var now = clock.GetUtcNow().UtcDateTime;
        var reason = ClientText.Clean(request.Reason) is { Length: > 0 } text ? ClientText.Limit(text, MaxReasonLength) : "Không ghi lý do";
        AddHistory(mission, MissionStatus.Cancelled, userId, reason, now);
        var log = Log("TASK_CANCELLED", mission, userId, now);
        log.EventKind = "info";
        log.DisplayText = ClientText.Limit($"Operator huỷ {mission.MissionCode}: {reason}", MaxReasonLength); // the column is as long as a reason
        db.ActivityLogs.Add(log);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await plans.RefreshDraftAsync(userId, floor, "Lập lại vì có nhiệm vụ bị huỷ", mission.Id, cancellationToken);
        await PublishAsync(mission, "TASK_CANCELLED", userId, now, reason, cancellationToken);
        return new TaskCommandResult(true);
    }

    public Task<TaskCommandResult> RedeliverAsync(string code, Guid userId, string floor, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => RedeliverOnceAsync(code, userId, floor, cancellationToken), cancellationToken);

    private async Task<TaskCommandResult> RedeliverOnceAsync(string code, Guid userId, string floor, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, cancellationToken);
        var mission = await LockMissionAsync(code, cancellationToken);
        if (Access(mission, floor) is { } denied) return TaskCommandResult.Failure(denied);
        if (mission!.Status != MissionStatus.DeliveryFailed) return TaskCommandResult.Failure(TaskCommandError.NotFailed);
        if (mission.OnboardSince is not null) return TaskCommandResult.Failure(TaskCommandError.CargoOnRobot);

        var now = clock.GetUtcNow().UtcDateTime;
        await KeepAttemptAsync(mission, now, cancellationToken);
        AddHistory(mission, MissionStatus.Rescheduled, userId, "Giao lại", now);
        (mission.TripId, mission.Trip, mission.SlotNo) = (null, null, null);
        (mission.PickedUpAt, mission.StartedAt, mission.CompletedAt) = (null, null, null);
        (mission.FailReason, mission.FailNote) = (null, null);
        if (mission.Priority == MissionPriority.Normal) mission.Priority = MissionPriority.High;
        var log = Log("TASK_REDELIVERED", mission, userId, now);
        log.EventKind = "info";
        log.DisplayText = $"Operator đưa {mission.MissionCode} về hàng chờ để giao lại (RESCHEDULED, ưu tiên {(mission.Priority == MissionPriority.Urgent ? "Khẩn" : "Cao")})";
        db.ActivityLogs.Add(log);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await plans.IncludeNewMissionsAsync(floor, "Tự soạn vì có đơn cần giao lại", cancellationToken);
        await PublishAsync(mission, "TASK_REDELIVERED", userId, now, "Giao lại", cancellationToken);
        return new TaskCommandResult(true);
    }

    private async Task<Mission?> LockMissionAsync(string code, CancellationToken ct) => await db.Missions
        .FromSqlInterpolated($"SELECT * FROM public.\"Missions\" WHERE \"MissionCode\" = {code} FOR UPDATE")
        .Include(mission => mission.Zone).Include(mission => mission.Item).Include(mission => mission.Trip).ThenInclude(trip => trip!.TripStops)
        .SingleOrDefaultAsync(ct);

    // The mission leaves its trip, so the failed delivery would otherwise be lost.
    private async Task KeepAttemptAsync(Mission mission, DateTime now, CancellationToken ct)
    {
        var attempts = await db.MissionDeliveryAttempts.Where(value => value.MissionId == mission.Id).Select(value => new { value.AttemptNo, value.TripId }).ToListAsync(ct);
        if (mission.Trip is not { } trip || attempts.Any(value => value.TripId == trip.Id)) return;
        var stop = trip.TripStops.FirstOrDefault(value => value.Action == TripStopAction.Drop && value.LocationId == mission.ToLocationId);
        db.MissionDeliveryAttempts.Add(new MissionDeliveryAttempt { Id = Guid.NewGuid(), MissionId = mission.Id,
            AttemptNo = attempts.Select(value => value.AttemptNo).DefaultIfEmpty().Max() + 1, TripId = trip.Id, RobotId = trip.RobotId, SlotNo = mission.SlotNo,
            ReleasedAt = trip.DispatchedAt, ArrivedAt = stop?.ArrivedAt, ConfirmedAt = stop?.DepartedAt, ConfirmMode = stop?.ArrivedAt is null ? null : "TIMEOUT",
            WaitSeconds = stop is { ArrivedAt: { } arrived, DepartedAt: { } departed } ? (int)(departed - arrived).TotalSeconds : null,
            WeightKg = mission.WeightKgSnapshot, FailNote = mission.FailNote is { } text ? ClientText.Limit(text, 500) : null, ReturnedAt = mission.ReturnedAt, CreatedAt = now });
    }

    private void AddHistory(Mission mission, MissionStatus to, Guid userId, string reason, DateTime now)
    {
        db.MissionStatusHistories.Add(new MissionStatusHistory { Id = Guid.NewGuid(), MissionId = mission.Id, ChangedAt = now, ChangedByUserId = userId,
            FromStatus = mission.Status, ToStatus = to, Reason = reason });
        mission.Status = to;
        mission.Version++;
    }

    private static TaskCommandError? Access(Mission? mission, string floor) =>
        mission is null ? TaskCommandError.NotFound : mission.Zone.Code != floor ? TaskCommandError.FloorForbidden : null;

    private static bool IsWaiting(Mission mission) => mission.Status is MissionStatus.Pending or MissionStatus.Rescheduled;

    // A deadline that is not touched may already have passed.
    private static bool TryDeadline(string? input, DateTime? current, DateTime now, out DateTime? deadline, out TaskCommandError error)
    {
        (deadline, error) = (null, TaskCommandError.DeadlineInvalid);
        var text = ClientText.Clean(input);
        if (text.Length == 0) return true;
        if (!VietnamTime.TryParseClock(text, out var time)) return false;
        if (current is { } value && VietnamTime.Clock(value) == time.ToString(@"hh\:mm"))
        {
            deadline = current;
            return true;
        }
        deadline = VietnamTime.NextDeadline(time, now);
        error = TaskCommandError.DeadlinePassed;
        return deadline > now;
    }

    private static ActivityLog Log(string action, Mission mission, Guid userId, DateTime now) =>
        new() { UserId = userId, Timestamp = now, Action = action, TargetObject = Target(mission), ZoneId = mission.ZoneId };

    private static string Target(Mission mission) => $"Mission:{mission.Id:D}";

    private async Task PublishAsync(Mission mission, string action, Guid userId, DateTime now, string? reason, CancellationToken ct)
    {
        if (realtime is not null)
        {
            await realtime.PublishTaskUpdatedAsync(mission.Zone.Code,
                new MissionRealtimeUpdate(mission.Id, DatabaseNames.Of(mission.Status), mission.Trip?.RobotId, mission.SlotNo, reason), ct);
            await realtime.PublishQueueChangedAsync(mission.Zone.Code, await db.CountWaitingAsync(mission.ZoneId, ct), ct);
        }
        if (activityRealtime is not null)
            await activityRealtime.PublishAsync(mission.Zone.Code, new ActivityRealtimeEvent(now, action, Target(mission), userId), ct);
    }
}
