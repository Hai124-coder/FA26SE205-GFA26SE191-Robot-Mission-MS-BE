using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Schedules.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Schedules;

/// <summary>
/// Runs recurring schedules on time (runSchedule of engine.js). A slot that passed while the API was off is not run late: only slots from
/// the start of the worker on. A run without a robot keeps waiting for the first free one, also after SCHEDULE_LATE (E1), until the day ends.
/// </summary>
public sealed class ScheduleWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ScheduleWorker> logger) : BackgroundService
{
    private static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(1);
    private readonly DateTime startedAt = clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Schedule worker cycle failed."); }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var processor = scope.ServiceProvider.GetRequiredService<ScheduleRunProcessor>();
        var now = clock.GetUtcNow().UtcDateTime;
        var maxWaitMinutes = await GetMaxWaitMinutesAsync(db, ct);
        var local = VietnamTime.Local(now);
        var today = VietnamTime.StartOfDay(now);
        var weekday = local.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)local.DayOfWeek;
        var time = TimeOnly.FromTimeSpan(local.TimeOfDay);

        var schedules = await db.MissionSchedules
            .Include(x => x.MissionType)
            .Include(x => x.MissionScheduleStops).ThenInclude(x => x.Location)
            .Where(x => x.IsActive && x.MissionType.IsActive && x.DeletedAt == null && x.DaysOfWeek.Contains(weekday) && x.RunTime <= time)
            .ToListAsync(ct);

        foreach (var schedule in schedules)
        {
            var scheduledFor = today + schedule.RunTime.ToTimeSpan();
            if (scheduledFor < startedAt - StartGrace) continue;
            if (await db.MissionScheduleRuns.AnyAsync(x => x.ScheduleId == schedule.Id && !x.IsManual && x.ScheduledFor == scheduledFor, ct)) continue;

            var run = new MissionScheduleRun
            {
                Id = Guid.NewGuid(),
                ScheduleId = schedule.Id,
                ScheduledFor = scheduledFor,
                Status = ScheduleRunStatus.WaitingForRobot,
                CreatedAt = now,
                RouteSnapshot = JsonSerializer.Serialize(new
                {
                    missionTypeCode = schedule.MissionType.Code,
                    floor = schedule.ZoneId,
                    stops = schedule.MissionScheduleStops.OrderBy(x => x.Seq).Select(x => new { x.Seq, code = x.Location.Code })
                })
            };
            db.MissionScheduleRuns.Add(run);
            db.ActivityLogs.Add(new ActivityLog { Timestamp = now, Action = "SCHEDULE_RUN_CREATED", TargetObject = $"ScheduleRun:{run.Id:D}" });
            await db.SaveChangesAsync(ct);
        }

        // A run of an earlier day that never got a robot is dropped: the next slot runs instead.
        await db.MissionScheduleRuns
            .Where(x => (x.Status == ScheduleRunStatus.WaitingForRobot || x.Status == ScheduleRunStatus.Late) && x.ScheduledFor < today)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ScheduleRunStatus.Cancelled).SetProperty(x => x.FailureReason, "EXPIRED")
                .SetProperty(x => x.CompletedAt, now).SetProperty(x => x.LastEvaluatedAt, now), ct);

        // Includes manual runs created through POST /schedules/{id}/run, which must be dispatched too.
        var waitingRunIds = await db.MissionScheduleRuns
            .Where(x => (x.Status == ScheduleRunStatus.WaitingForRobot || x.Status == ScheduleRunStatus.Late) && x.Schedule.DeletedAt == null)
            .OrderBy(x => x.ScheduledFor)
            .Select(x => x.Id)
            .ToListAsync(ct);

        foreach (var runId in waitingRunIds)
        {
            var result = await processor.EvaluateAsync(runId, maxWaitMinutes, now, ct);
            logger.LogDebug("Schedule run {RunId} evaluated as {Result}", runId, result);
        }
    }

    private static async Task<int> GetMaxWaitMinutesAsync(RobotMissionDbContext db, CancellationToken ct)
    {
        var configured = await db.SystemSettings.Where(x => x.Key == "Schedule.MaxWaitMinutes")
            .Select(x => x.Value).SingleOrDefaultAsync(ct);
        return int.TryParse(configured, out var value) && value > 0 ? value : 15;
    }
}
