using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Configuration.Services;
using RobotMissionMS.Business.Features.Schedules.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Schedules.Services;

/// <summary>SC-15: saveSched, schedToggle and schedRun of engine.js, by schedule code.</summary>
public sealed class ScheduleService(RobotMissionDbContext db, ScheduleRunProcessor processor, IConfigurationService configuration) : IScheduleService
{
    private static readonly List<int> EveryDay = [1, 2, 3, 4, 5, 6, 7];

    public async Task<IReadOnlyList<ScheduleResponse>> ListAsync(string? floor, CancellationToken ct = default)
    {
        var query = Schedules().AsNoTracking().Where(x => x.DeletedAt == null);
        if (floor is not null) query = query.Where(x => x.Zone.Code == floor);
        var schedules = await query.OrderBy(x => x.CreatedAt).ThenBy(x => x.ScheduleCode.Length).ThenBy(x => x.ScheduleCode).ToListAsync(ct);
        var latest = await LatestRunsAsync(schedules.Select(x => x.Id).ToArray(), ct);
        var now = DateTime.UtcNow;
        return schedules.Select(x => Map(x, latest.GetValueOrDefault(x.Id), now)).ToList();
    }

    public async Task<ScheduleWriteResult> CreateAsync(Guid user, string operatorFloor, ScheduleRequest request, CancellationToken ct = default)
    {
        var checkedRequest = await CheckAsync(request, operatorFloor, ct);
        if (checkedRequest.Error is { } error) return ScheduleWriteResult.Failure(error);
        var (type, zone, time, days, stops) = checkedRequest.Value!;

        var now = DateTime.UtcNow;
        var schedule = new MissionSchedule
        {
            Id = Guid.NewGuid(), Name = Name(type, zone, time), MissionTypeId = type.Id, MissionType = type, ZoneId = zone.Id, Zone = zone, DaysOfWeek = days,
            RunTime = time, IsActive = true, CreatedByUserId = user, CreatedAt = now
        };
        AddStops(schedule, stops);
        db.MissionSchedules.Add(schedule);
        await db.SaveChangesAsync(ct);
        db.ActivityLogs.Add(Activity(user, now, "SCHEDULE_CREATED", schedule, $"Tạo lịch {schedule.ScheduleCode} · {type.Name} {zone.Code} · {time:HH\\:mm}"));
        await db.SaveChangesAsync(ct);
        return new ScheduleWriteResult { Response = Map(schedule, null, now), Changed = true };
    }

    public async Task<ScheduleWriteResult> UpdateAsync(string code, Guid user, string operatorFloor, ScheduleRequest request, CancellationToken ct = default)
    {
        var (schedule, denied) = await FindAsync(code, operatorFloor, ct);
        if (denied is { } notAllowed) return ScheduleWriteResult.Failure(notAllowed);
        var checkedRequest = await CheckAsync(request, operatorFloor, ct);
        if (checkedRequest.Error is { } error) return ScheduleWriteResult.Failure(error);
        var (type, zone, time, days, stops) = checkedRequest.Value!;

        var oldStops = schedule!.MissionScheduleStops.OrderBy(x => x.Seq).Select(x => x.LocationId).ToList();
        var changed = schedule.MissionTypeId != type.Id || schedule.ZoneId != zone.Id || schedule.RunTime != time
            || !schedule.DaysOfWeek.SequenceEqual(days) || !oldStops.SequenceEqual(stops.Select(x => x.Id));
        var now = DateTime.UtcNow;
        if (changed)
        {
            schedule.Name = Name(type, zone, time); schedule.MissionTypeId = type.Id; schedule.MissionType = type; schedule.ZoneId = zone.Id; schedule.Zone = zone;
            schedule.RunTime = time; schedule.DaysOfWeek = days;
            db.MissionScheduleStops.RemoveRange(schedule.MissionScheduleStops);
            schedule.MissionScheduleStops.Clear();
            AddStops(schedule, stops);
            db.ActivityLogs.Add(Activity(user, now, "SCHEDULE_UPDATED", schedule, $"Sửa lịch {schedule.ScheduleCode} · {type.Name} {zone.Code} · {time:HH\\:mm}"));
            await db.SaveChangesAsync(ct);
        }
        var latest = await LatestRunsAsync([schedule.Id], ct);
        return new ScheduleWriteResult { Response = Map(schedule, latest.GetValueOrDefault(schedule.Id), now), Changed = changed };
    }

    public async Task<ScheduleWriteResult> SetStatusAsync(string code, Guid user, string operatorFloor, bool active, CancellationToken ct = default)
    {
        var (schedule, denied) = await FindAsync(code, operatorFloor, ct);
        if (denied is { } notAllowed) return ScheduleWriteResult.Failure(notAllowed);
        var now = DateTime.UtcNow;
        var changed = schedule!.IsActive != active;
        if (changed)
        {
            schedule.IsActive = active;
            db.ActivityLogs.Add(Activity(user, now, active ? "SCHEDULE_ENABLED" : "SCHEDULE_DISABLED", schedule, $"{(active ? "Bật" : "Tắt")} lịch {schedule.ScheduleCode}"));
            await db.SaveChangesAsync(ct);
        }
        var latest = await LatestRunsAsync([schedule.Id], ct);
        return new ScheduleWriteResult { Response = Map(schedule, latest.GetValueOrDefault(schedule.Id), now), Changed = changed };
    }

    public async Task<ScheduleWriteResult> DeleteAsync(string code, Guid user, string operatorFloor, CancellationToken ct = default)
    {
        var (schedule, denied) = await FindAsync(code, operatorFloor, ct);
        if (denied is { } notAllowed) return ScheduleWriteResult.Failure(notAllowed);
        if (await db.MissionScheduleRuns.AnyAsync(x => x.ScheduleId == schedule!.Id && (x.Status == ScheduleRunStatus.WaitingForRobot || x.Status == ScheduleRunStatus.Late), ct))
            return ScheduleWriteResult.Failure(ScheduleError.HasOpenRun);
        var now = DateTime.UtcNow;
        schedule!.DeletedAt = now;
        db.ActivityLogs.Add(Activity(user, now, "SCHEDULE_DELETED", schedule, $"Xoá lịch {schedule.ScheduleCode}"));
        await db.SaveChangesAsync(ct);
        return new ScheduleWriteResult { Changed = true };
    }

    /// <summary>schedRun: one run now. It is evaluated at once; without a free robot it keeps waiting like a run of the worker.</summary>
    public async Task<ScheduleWriteResult> RunAsync(string code, Guid user, string operatorFloor, string? key, CancellationToken ct = default)
    {
        var (schedule, denied) = await FindAsync(code, operatorFloor, ct);
        if (denied is { } notAllowed) return ScheduleWriteResult.Failure(notAllowed);
        var maxWait = (await configuration.GetAsync(ct)).ScheduleMaxWaitMinutes;
        key = string.IsNullOrWhiteSpace(key) ? Guid.NewGuid().ToString("N") : key.Trim();

        var run = await db.MissionScheduleRuns.AsNoTracking().SingleOrDefaultAsync(x => x.ScheduleId == schedule!.Id && x.IsManual && x.IdempotencyKey == key, ct);
        if (run is null)
        {
            if (await db.MissionScheduleRuns.AnyAsync(x => x.ScheduleId == schedule!.Id && (x.Status == ScheduleRunStatus.WaitingForRobot || x.Status == ScheduleRunStatus.Late), ct))
                return ScheduleWriteResult.Failure(ScheduleError.RunInProgress);
            var now = DateTime.UtcNow;
            run = NewRun(schedule!, now, now, manual: true);
            run.IdempotencyKey = key;
            run.RequestedByUserId = user;
            db.MissionScheduleRuns.Add(run);
            db.ActivityLogs.Add(Activity(user, now, "SCHEDULE_RUN_REQUESTED", schedule!, $"Chạy ngay lịch {schedule!.ScheduleCode}"));
            await db.SaveChangesAsync(ct);
            if (run.Status == ScheduleRunStatus.WaitingForRobot) await processor.EvaluateAsync(run.Id, maxWait, now, ct, notify: false);
            run = await db.MissionScheduleRuns.AsNoTracking().SingleAsync(x => x.Id == run.Id, ct);
        }

        var robot = run.MissionId is { } missionId
            ? await db.Missions.AsNoTracking().Where(x => x.Id == missionId).Select(x => x.Trip!.Robot.RobotCode).SingleOrDefaultAsync(ct) : null;
        var outcome = run.FailureReason switch
        {
            _ when run.Status == ScheduleRunStatus.MissionCreated => ScheduleRunOutcome.Started,
            "TYPE_DISABLED" => ScheduleRunOutcome.TypeDisabled,
            "NO_STOPS" => ScheduleRunOutcome.NoStops,
            "FLOOR_MAINTENANCE" => ScheduleRunOutcome.FloorMaintenance,
            "MAP_NO_ROUTE" => ScheduleRunOutcome.NoRoute,
            "MAP_NOT_PUBLISHED" => ScheduleRunOutcome.MapNotPublished,
            _ => ScheduleRunOutcome.Waiting
        };
        var latest = await LatestRunsAsync([schedule!.Id], ct);
        return new ScheduleWriteResult
        {
            Response = Map(schedule, latest.GetValueOrDefault(schedule.Id), DateTime.UtcNow), Changed = true, Outcome = outcome, Robot = robot, MaxWaitMinutes = maxWait
        };
    }

    /// <summary>A run of the worker or of "Chạy thử ngay". A disabled type or a floor without points fails at once, like runSchedule.</summary>
    public static MissionScheduleRun NewRun(MissionSchedule schedule, DateTime scheduledFor, DateTime now, bool manual)
    {
        var stops = schedule.MissionScheduleStops.OrderBy(x => x.Seq).Select(x => new { x.Seq, code = x.Location.Code }).ToList();
        var failure = !schedule.MissionType.IsActive ? "TYPE_DISABLED" : stops.Count == 0 ? "NO_STOPS" : null;
        return new MissionScheduleRun
        {
            Id = Guid.NewGuid(), ScheduleId = schedule.Id, ScheduledFor = scheduledFor, IsManual = manual, CreatedAt = now,
            Status = failure is null ? ScheduleRunStatus.WaitingForRobot : ScheduleRunStatus.Failed, FailureReason = failure,
            CompletedAt = failure is null ? null : now, LastEvaluatedAt = failure is null ? null : now,
            RouteSnapshot = JsonSerializer.Serialize(new { missionTypeCode = schedule.MissionType.Code, floor = schedule.Zone.Code, stops })
        };
    }

    private IQueryable<MissionSchedule> Schedules() => db.MissionSchedules.Include(x => x.MissionType).ThenInclude(x => x.RobotType).Include(x => x.Zone)
        .Include(x => x.MissionScheduleStops).ThenInclude(x => x.Location);

    private async Task<(MissionSchedule? Schedule, ScheduleError? Error)> FindAsync(string code, string operatorFloor, CancellationToken ct)
    {
        var schedule = await Schedules().SingleOrDefaultAsync(x => x.ScheduleCode == code.Trim() && x.DeletedAt == null, ct);
        if (schedule is null) return (null, ScheduleError.NotFound);
        return schedule.Zone.Code != operatorFloor ? (null, ScheduleError.FloorForbidden) : (schedule, null);
    }

    private sealed record CheckedRequest(MissionType Type, Zone Zone, TimeOnly Time, List<int> Days, List<Location> Stops);

    // saveSched: type, floor, time in this order, then the floor of the Operator.
    private async Task<(CheckedRequest? Value, ScheduleError? Error)> CheckAsync(ScheduleRequest request, string operatorFloor, CancellationToken ct)
    {
        var type = await db.MissionTypes.Include(x => x.RobotType)
            .SingleOrDefaultAsync(x => x.Code == (request.MissionType ?? "").Trim() && x.IsActive && x.Mode == MissionMode.Schedule, ct);
        if (type is null) return (null, ScheduleError.TypeRequired);
        var zone = await db.Zones.SingleOrDefaultAsync(x => x.Code == (request.Floor ?? "").Trim() && x.IsActive, ct);
        if (zone is null) return (null, ScheduleError.FloorRequired);
        if (!VietnamTime.TryParseClock(request.Time?.Trim(), out var clock)) return (null, ScheduleError.TimeRequired);
        if (zone.Code != operatorFloor) return (null, ScheduleError.FloorForbidden);
        var days = request.Recurrence is { Count: > 0 } given ? given : EveryDay;
        if (days.Any(x => x is < 1 or > 7) || days.Distinct().Count() != days.Count) return (null, ScheduleError.DaysInvalid);
        List<Location> stops;
        if (request.Stops is { Count: > 0 } codes)
        {
            var found = await db.Locations.Where(x => codes.Contains(x.Code) && x.ZoneId == zone.Id && x.IsActive).ToListAsync(ct);
            if (found.Count != codes.Count || codes.Distinct().Count() != codes.Count) return (null, ScheduleError.StopsInvalid);
            stops = codes.Select(code => found.Single(x => x.Code == code)).ToList();
        }
        else stops = await FloorStopsAsync(zone.Id, type.Code, ct);
        return (new CheckedRequest(type, zone, TimeOnly.FromTimeSpan(clock), days.OrderBy(x => x).ToList(), stops), null);
    }

    /// <summary>runSchedule: waste points (then the waste station) or corridor points of the floor, from west to east.</summary>
    private async Task<List<Location>> FloorStopsAsync(Guid zoneId, string typeCode, CancellationToken ct)
    {
        var kind = typeCode == "WASTE_COLLECTION" ? LocationKind.WastePoint : LocationKind.Corridor;
        var points = await db.Locations.Where(x => x.ZoneId == zoneId && x.IsActive && x.Kind == kind).ToListAsync(ct);
        var nodes = await db.MapNodes.AsNoTracking().Where(x => x.MapVersion.ZoneId == zoneId && x.MapVersion.Status == MapVersionStatus.Published)
            .Select(x => new { x.Code, x.CoordX }).ToListAsync(ct);
        var east = nodes.GroupBy(x => x.Code).ToDictionary(x => x.Key, x => x.First().CoordX);
        var stops = points.OrderBy(x => east.GetValueOrDefault(x.MapNodeCode, double.MaxValue)).ThenBy(x => x.Code).ToList();
        if (kind == LocationKind.WastePoint
            && await db.Locations.Where(x => x.ZoneId == zoneId && x.IsActive && x.Kind == LocationKind.WasteStation).OrderBy(x => x.Code).FirstOrDefaultAsync(ct) is { } station)
            stops.Add(station);
        return stops;
    }

    private static void AddStops(MissionSchedule schedule, IReadOnlyList<Location> stops)
    {
        for (var index = 0; index < stops.Count; index++)
            schedule.MissionScheduleStops.Add(new MissionScheduleStop { Id = Guid.NewGuid(), ScheduleId = schedule.Id, Seq = index + 1, LocationId = stops[index].Id, Location = stops[index] });
    }

    private sealed record LatestRun(DateTime ScheduledFor, ScheduleRunStatus Status, string? FailureReason, MissionStatus? MissionStatus);

    private async Task<Dictionary<Guid, LatestRun>> LatestRunsAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var runs = await db.MissionScheduleRuns.AsNoTracking().Where(x => ids.Contains(x.ScheduleId))
            .Select(x => new { x.ScheduleId, x.ScheduledFor, x.CreatedAt, x.Status, x.FailureReason, MissionStatus = x.Mission == null ? (MissionStatus?)null : x.Mission.Status })
            .ToListAsync(ct);
        return runs.GroupBy(x => x.ScheduleId).ToDictionary(x => x.Key, x =>
        {
            var run = x.OrderByDescending(value => value.ScheduledFor).ThenByDescending(value => value.CreatedAt).First();
            return new LatestRun(run.ScheduledFor, run.Status, run.FailureReason, run.MissionStatus);
        });
    }

    private static ScheduleResponse Map(MissionSchedule schedule, LatestRun? latest, DateTime now) => new()
    {
        Code = schedule.ScheduleCode, Name = schedule.Name, MissionTypeCode = schedule.MissionType.Code, MissionTypeName = schedule.MissionType.Name,
        MissionTypeActive = schedule.MissionType.IsActive, RobotTypeCode = schedule.MissionType.RobotType.TypeCode, RobotTypeName = schedule.MissionType.RobotType.Name,
        Floor = schedule.Zone.Code, DaysOfWeek = schedule.DaysOfWeek.OrderBy(x => x).ToList(), RunTime = schedule.RunTime.ToString("HH:mm"),
        Stops = schedule.MissionScheduleStops.OrderBy(x => x.Seq).Select(x => x.Location.Code).ToList(), IsActive = schedule.IsActive,
        LastRunAt = latest?.ScheduledFor, LastResult = latest is null ? null : RunStatus(latest.Status), LastFailureReason = latest?.FailureReason,
        LastMissionStatus = latest?.MissionStatus is { } status ? MissionStatusCode(status) : null, NextRunAt = NextRunAt(schedule, now)
    };

    private static DateTime? NextRunAt(MissionSchedule schedule, DateTime now)
    {
        if (!schedule.IsActive) return null;
        for (var offset = 0; offset <= 7; offset++)
        {
            var day = VietnamTime.StartOfDay(now).AddDays(offset);
            var local = VietnamTime.Local(day);
            var weekday = local.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)local.DayOfWeek;
            var candidate = day + schedule.RunTime.ToTimeSpan();
            if (schedule.DaysOfWeek.Contains(weekday) && candidate > now) return candidate;
        }
        return null;
    }

    private static string Name(MissionType type, Zone zone, TimeOnly time) => $"{type.Name} {zone.Code} {time:HH\\:mm}";

    private static string RunStatus(ScheduleRunStatus status) => status switch
    {
        ScheduleRunStatus.WaitingForRobot => "WAITING_FOR_ROBOT", ScheduleRunStatus.MissionCreated => "MISSION_CREATED", ScheduleRunStatus.Late => "LATE",
        ScheduleRunStatus.Failed => "FAILED", _ => "CANCELLED"
    };

    private static string MissionStatusCode(MissionStatus status) => status switch
    {
        MissionStatus.Completed => "COMPLETED", MissionStatus.CompletedByHuman => "COMPLETED_BY_HUMAN", MissionStatus.Cancelled => "CANCELLED",
        MissionStatus.DeliveryFailed => "DELIVERY_FAILED", MissionStatus.Pending => "PENDING", MissionStatus.Rescheduled => "RESCHEDULED",
        MissionStatus.Assigned => "ASSIGNED", _ => "IN_PROGRESS"
    };

    private static ActivityLog Activity(Guid user, DateTime now, string action, MissionSchedule schedule, string text) => new()
    {
        UserId = user, Timestamp = now, Action = action, TargetObject = $"Schedule:{schedule.Id:D}", ZoneId = schedule.ZoneId, DisplayText = text
    };
}
