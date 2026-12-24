using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.Business.Features.ActivityLogs.Services;

namespace RobotMissionMS.Business.Features.Schedules.Services;

/// <summary>
/// Evaluates one persisted schedule run. It is safe to call repeatedly. A LATE run is still dispatched when a robot frees up (docs/03 E1:
/// the schedule waits for the first free robot); SCHEDULE_LATE is raised once.
/// </summary>
public sealed class ScheduleRunProcessor(
    RobotMissionDbContext db,
    ScheduledRouteDispatchService dispatcher,
    IActivityRealtimePublisher? activityRealtime = null,
    IIncidentCommandService? incidents = null,
    IToastPublisher? toasts = null)
{
    public async Task<ScheduledRouteDispatchResult> EvaluateAsync(
        Guid runId,
        int maxWaitMinutes,
        DateTime now,
        CancellationToken cancellationToken = default,
        bool notify = true)
    {
        var run = await db.MissionScheduleRuns
            .Include(x => x.Schedule).ThenInclude(x => x.Zone)
            .Include(x => x.Schedule).ThenInclude(x => x.MissionType)
            .SingleOrDefaultAsync(x => x.Id == runId, cancellationToken);

        if (run is null || run.Status is not (ScheduleRunStatus.WaitingForRobot or ScheduleRunStatus.Late))
            return ScheduledRouteDispatchResult.AlreadyCreated;
        var floor = run.Schedule.Zone.Code;
        var name = run.Schedule.ScheduleCode;
        var firstLook = run.LastEvaluatedAt is null;

        var result = await dispatcher.DispatchAsync(run.Id, cancellationToken);
        if (result == ScheduledRouteDispatchResult.AlreadyCreated) return result;
        if (result == ScheduledRouteDispatchResult.Created)
        {
            if (toasts is not null && notify)
            {
                var robot = await db.Missions.AsNoTracking().Where(x => x.Id == run.MissionId).Select(x => x.Trip!.Robot.RobotCode).SingleOrDefaultAsync(cancellationToken);
                await toasts.ToastAsync(floor, $"{(run.IsManual ? "Chạy thử" : "Tới giờ")}: {robot} bắt đầu {run.Schedule.MissionType.Name.ToLowerInvariant()} {floor}", cancellationToken: cancellationToken);
            }
            return result;
        }

        await db.Entry(run).ReloadAsync(cancellationToken);
        if (run.Status is not (ScheduleRunStatus.WaitingForRobot or ScheduleRunStatus.Late))
            return result;

        run.LastEvaluatedAt = now;
        run.FailureReason = FailureReason(result);
        var late = run.Status == ScheduleRunStatus.WaitingForRobot && now >= run.ScheduledFor.AddMinutes(maxWaitMinutes);
        if (late)
        {
            run.Status = ScheduleRunStatus.Late;
            run.LateAt = now;
            db.ActivityLogs.Add(new ActivityLog { Timestamp = now, Action = "SCHEDULE_RUN_LATE", TargetObject = $"ScheduleRun:{run.Id:D}", ZoneId = run.Schedule.ZoneId,
                EventKind = "warn", DisplayText = $"Lịch {name} chờ quá {maxWaitMinutes} phút, chưa có robot" });
        }
        await db.SaveChangesAsync(cancellationToken);

        if (late && run.LateAlertId is null)
        {
            var alertId = await RaiseLateAsync(run, name, maxWaitMinutes, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            // Written straight to the row: the incident service may have started its work over, and then the run is no longer tracked.
            await db.MissionScheduleRuns.Where(x => x.Id == run.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LateAlertId, alertId), cancellationToken);
            if (activityRealtime is not null)
                await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(now, "SCHEDULE_RUN_LATE", $"ScheduleRun:{run.Id:D}", null), cancellationToken);
        }
        else if (firstLook && notify && result == ScheduledRouteDispatchResult.NoEligibleRobot && toasts is not null)
            await toasts.ToastAsync(floor, $"Lịch {name}: robot chưa sẵn sàng, chờ tối đa {maxWaitMinutes} phút", cancellationToken: cancellationToken);
        return result;
    }

    /// <summary>E1 through the incident service, like every other incident: timeline, proposal "Ghi nhận", incident.created and a toast.</summary>
    private async Task<Guid> RaiseLateAsync(MissionScheduleRun run, string name, int maxWaitMinutes, DateTime now, CancellationToken ct)
    {
        var why = $"lịch {name} chờ quá {maxWaitMinutes} phút, chưa có robot rảnh và đủ pin";
        if (incidents is not null)
        {
            var raised = await incidents.RaiseAsync(new RaiseIncidentRequest { Type = "SCHEDULE_LATE", Alert = true, ZoneId = run.Schedule.ZoneId, ScenarioCode = "E1", Why = why }, ct);
            if (raised.IsSuccess && await db.Alerts.AsNoTracking().Where(x => x.AlertCode == raised.Code).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct) is { } id)
                return id;
        }
        var alert = new Alert
        {
            Id = Guid.NewGuid(), AlertType = "SCHEDULE_LATE", ScenarioCode = "E1", ZoneId = run.Schedule.ZoneId, Message = $"Phát hiện: Lịch định kỳ quá hạn chờ · {why}",
            Category = AlertCategory.System, Severity = AlertSeverity.Info, Status = AlertStatus.Open, CreatedAt = now
        };
        db.Alerts.Add(alert);
        return alert.Id;
    }

    private static string FailureReason(ScheduledRouteDispatchResult result) => result switch
    {
        ScheduledRouteDispatchResult.NoEligibleRobot => "NO_ELIGIBLE_ROBOT",
        ScheduledRouteDispatchResult.MapNotPublished => "MAP_NOT_PUBLISHED",
        ScheduledRouteDispatchResult.InvalidSnapshot => "INVALID_ROUTE_SNAPSHOT",
        ScheduledRouteDispatchResult.FloorMaintenance => "FLOOR_MAINTENANCE",
        ScheduledRouteDispatchResult.NoRoute => "MAP_NO_ROUTE",
        _ => "DISPATCH_NOT_CREATED"
    };
}
