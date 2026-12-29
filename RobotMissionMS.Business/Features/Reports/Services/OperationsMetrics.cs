using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Reports.Services;

/// <summary>One mission as the statistics of engine.js see it: delivered at the arrival at the department, released at the first dispatch.</summary>
public sealed record MissionFact(Guid Id, string Code, string Type, bool Delivery, MissionStatus Status, string Floor, Guid? RobotId,
    string? DestinationCode, string? DestinationName, string? DestinationFloor, DateTime CreatedAt, DateTime? CompletedAt, DateTime? ArrivedAt,
    DateTime? ReleasedAt, DateTime? DeadlineAt, bool HadIncident, bool WaitedForRobot)
{
    public bool Done => OperationsMetrics.IsDone(Status);
    public bool Failed => Status == MissionStatus.DeliveryFailed;
    public bool Closed => Done || Status == MissionStatus.Cancelled;
    public DateTime? DeliveredAt => Done ? ArrivedAt ?? CompletedAt : null;

    /// <summary>isLate of engine.js: 60 seconds of grace after the deadline; a failed or cancelled mission is not late.</summary>
    public bool IsLate(DateTime now)
    {
        if (DeadlineAt is not { } deadline || Status == MissionStatus.Cancelled || Failed) return false;
        return (Done ? DeliveredAt ?? now : ArrivedAt ?? now) >= deadline.AddSeconds(OperationsMetrics.GraceSeconds);
    }

    /// <summary>lateCause of engine.js, in its order.</summary>
    public string LateCause(DateTime now)
    {
        if (HadIncident) return "INCIDENT";
        if (WaitedForRobot) return "WAIT_ROBOT";
        if (ReleasedAt is null && !Done && !Failed) return "WAIT_PLAN";
        var released = ReleasedAt ?? CreatedAt;
        return released - CreatedAt > (DeliveredAt ?? now) - released ? "WAIT_PLAN" : "TRANSIT";
    }
}

/// <summary>What a robot did with the missions it was sent with. Done, on time and late count what it delivered itself; a mission people had to deliver
/// instead is no failure for the hospital, but it is not done by the robot.</summary>
public sealed record RobotWork(int Done, int ByHuman, int Failed, int DeadlineCount, int LateCount)
{
    public static RobotWork Of(IReadOnlyCollection<MissionFact> missions, DateTime now)
    {
        var delivered = missions.Where(mission => mission.Status == MissionStatus.Completed).ToList();
        var withDeadline = delivered.Where(mission => mission.DeadlineAt is not null).ToList();
        return new RobotWork(delivered.Count, missions.Count(mission => mission.Status == MissionStatus.CompletedByHuman), missions.Count(mission => mission.Failed),
            withDeadline.Count, withDeadline.Count(mission => mission.IsLate(now)));
    }

    public double? Completion => OperationsMetrics.Ratio(Done, Done + ByHuman + Failed);
    public double? OnTime => DeadlineCount == 0 ? null : 1 - (double)LateCount / DeadlineCount;
}

/// <summary>Time a robot was watched since 06:00 and the part of it lost to faults, lost connection or maintenance.</summary>
public sealed record RobotAvailability(double ObservedSeconds, double LostSeconds)
{
    public double? Ratio => ObservedSeconds > 0 ? 1 - LostSeconds / ObservedSeconds : null;
}

/// <summary>Statistics of engine.js (PERF_W, GOAL, isLate, lateCause, mkScore, robotStats) over the database.</summary>
public static class OperationsMetrics
{
    public const int GraceSeconds = 60;
    public const int MaxReportDays = 93;
    public static readonly TimeSpan DayStart = TimeSpan.FromHours(6);
    public static readonly IReadOnlyList<string> LateCauses = ["INCIDENT", "WAIT_ROBOT", "WAIT_PLAN", "TRANSIT"];

    public static bool IsDone(MissionStatus status) => status is MissionStatus.Completed or MissionStatus.CompletedByHuman;
    public static double? Ratio(double part, double whole) => whole > 0 ? part / whole : null;

    /// <summary>mkScore of engine.js: 40 % done, 25 % on time, 35 % available; a missing part is left out and the weights scale up.</summary>
    public static int? Score(RobotWork work, double? availability)
    {
        if (work.Completion is not { } completion) return null;
        var parts = new List<(double Value, double Weight)> { (completion, 0.4) };
        if (work.OnTime is { } time) parts.Add((time, 0.25));
        if (availability is { } available) parts.Add((available, 0.35));
        return (int)Math.Round(parts.Sum(part => part.Value * part.Weight) / parts.Sum(part => part.Weight) * 100, MidpointRounding.AwayFromZero);
    }

    /// <summary>Missions of the day (Vietnam): created today, closed today or still open; with a robot only those on its trips.</summary>
    public static Expression<Func<Mission, bool>> OfDay(DateTime dayStart, Guid? robotId = null) => mission
        => (robotId == null || (mission.Trip != null && mission.Trip.RobotId == robotId))
        && (mission.CreatedAt >= dayStart || (mission.CompletedAt != null && mission.CompletedAt >= dayStart)
            || (mission.Status != MissionStatus.Completed && mission.Status != MissionStatus.CompletedByHuman && mission.Status != MissionStatus.Cancelled));

    public static async Task<List<MissionFact>> MissionsAsync(RobotMissionDbContext db, Expression<Func<Mission, bool>> filter, CancellationToken ct)
    {
        var rows = await db.Missions.AsNoTracking().Where(filter).Select(mission => new
        {
            mission.Id, mission.MissionCode, Type = mission.MissionType.Code, mission.MissionType.Mode, mission.Status, Floor = mission.Zone.Code,
            RobotId = mission.Trip == null ? (Guid?)null : mission.Trip.RobotId, Dispatched = mission.Trip == null ? null : mission.Trip.DispatchedAt,
            DestinationCode = mission.ToLocation == null ? null : mission.ToLocation.Code, DestinationName = mission.ToLocation == null ? null : mission.ToLocation.Name,
            DestinationFloor = mission.ToLocation == null ? null : mission.ToLocation.Zone.Code, mission.CreatedAt, mission.CompletedAt, mission.DeadlineAt,
            Arrived = mission.DeliveryAttempts.OrderByDescending(attempt => attempt.AttemptNo).Select(attempt => attempt.ArrivedAt).FirstOrDefault(),
            Released = mission.DeliveryAttempts.Min(attempt => attempt.ReleasedAt),
            Incident = mission.Alerts.Any() || mission.AlertMissions.Any() || (mission.Trip != null && mission.Trip.Alerts.Any()),
            Waited = db.DispatchPlanTasks.Any(task => task.MissionId == mission.Id && task.Status == DispatchPlanTaskStatus.Waiting)
        }).ToListAsync(ct);
        return rows.Select(row => new MissionFact(row.Id, row.MissionCode, row.Type, row.Mode == MissionMode.Batch, row.Status, row.Floor, row.RobotId,
            row.DestinationCode, row.DestinationName, row.DestinationFloor, row.CreatedAt, row.CompletedAt,
            row.Status is MissionStatus.InProgress || IsDone(row.Status) ? row.Arrived : null, row.Released ?? row.Dispatched, row.DeadlineAt,
            row.Incident, row.Waited)).ToList();
    }

    /// <summary>
    /// Availability of robotStats: from 06:00 (or registration) until now, suspended time left out. Faults come from the telemetry rows
    /// (one per change of the reported status), lost connection from the DISCONNECTED incidents, maintenance and suspension from the
    /// commands in the activity log and the state stored with the telemetry. A robot that never connected has no availability.
    /// </summary>
    public static async Task<Dictionary<Guid, RobotAvailability?>> AvailabilityAsync(RobotMissionDbContext db, IReadOnlyCollection<Guid> robotIds, DateTime now,
        CancellationToken ct)
    {
        var dayStart = VietnamTime.Today(DayStart, now);
        var robots = await db.Robots.AsNoTracking().Where(robot => robotIds.Contains(robot.Id))
            .Select(robot => new { robot.Id, robot.RobotCode, robot.CreatedAt, robot.AwaitingFirstConnection, robot.IsConnected, robot.LastHeartbeatAt, robot.State })
            .ToListAsync(ct);
        var telemetry = await db.TelemetrySnapshots.AsNoTracking().Where(row => robotIds.Contains(row.RobotId) && row.ReceivedAt >= dayStart && row.ReceivedAt <= now)
            .Select(row => new Observation(row.RobotId, row.ReceivedAt, row.ReportedStatus == "ERROR" || row.State == RobotState.Error, Mode(row.State)))
            .ToListAsync(ct);
        var disconnected = await db.Alerts.AsNoTracking().Where(alert => alert.RobotId != null && robotIds.Contains(alert.RobotId.Value) && alert.AlertType == "DISCONNECTED"
                && alert.CreatedAt <= now && (alert.Status != AlertStatus.Resolved || (alert.ResolvedAt ?? alert.AutoResolvedAt) >= dayStart))
            .Select(alert => new { RobotId = alert.RobotId!.Value, alert.CreatedAt, alert.Status, End = alert.ResolvedAt ?? alert.AutoResolvedAt }).ToListAsync(ct);
        var codes = robots.ToDictionary(robot => robot.RobotCode, robot => robot.Id);
        var commands = (await db.ActivityLogs.AsNoTracking().Where(log => log.Timestamp <= now && log.TargetObject.StartsWith("Robot:")
                && (log.Action == "ROBOT_MAINTENANCE_ENTERED" || log.Action == "ROBOT_BACK_IN_SERVICE" || log.Action == "ROBOT_SUSPENDED" || log.Action == "ROBOT_RESUMED"))
            .Select(log => new { log.Timestamp, log.Action, log.TargetObject }).ToListAsync(ct))
            .Select(log => (Code: log.TargetObject[6..].Split(';')[0], log.Timestamp, log.Action)).Where(log => codes.ContainsKey(log.Code))
            .Select(log => new Observation(codes[log.Code], log.Timestamp, null, log.Action switch
            {
                "ROBOT_MAINTENANCE_ENTERED" => RobotMode.Maintenance, "ROBOT_SUSPENDED" => RobotMode.Suspended, _ => RobotMode.Working
            })).ToList();

        var result = new Dictionary<Guid, RobotAvailability?>();
        foreach (var robot in robots)
        {
            var start = robot.CreatedAt > dayStart ? robot.CreatedAt : dayStart;
            if (robot.AwaitingFirstConnection || start >= now) { result[robot.Id] = null; continue; }
            var before = await db.TelemetrySnapshots.AsNoTracking().Where(row => row.RobotId == robot.Id && row.ReceivedAt < dayStart).OrderByDescending(row => row.ReceivedAt)
                .Select(row => new Observation(row.RobotId, start, row.ReportedStatus == "ERROR" || row.State == RobotState.Error, Mode(row.State))).FirstOrDefaultAsync(ct);
            var faults = telemetry.Where(row => row.RobotId == robot.Id).Prepend(before).OfType<Observation>().OrderBy(row => row.At).ToList();
            var modes = commands.Where(row => row.RobotId == robot.Id).Concat(faults).OrderBy(row => row.At).ToList();
            var initialMode = modes.Count == 0 ? Mode(robot.State) : RobotMode.Working;
            var offline = disconnected.Where(alert => alert.RobotId == robot.Id)
                .Select(alert => (From: alert.CreatedAt, To: alert.Status == AlertStatus.Resolved ? alert.End ?? now : now)).ToList();
            if (!robot.IsConnected && !disconnected.Any(alert => alert.RobotId == robot.Id && alert.Status != AlertStatus.Resolved))
                offline.Add((robot.LastHeartbeatAt ?? start, now));

            var cuts = modes.Select(row => row.At).Concat(offline.SelectMany(range => new[] { range.From, range.To }))
                .Where(at => at > start && at < now).Append(start).Append(now).Distinct().Order().ToList();
            double observed = 0, lost = 0;
            for (var index = 0; index + 1 < cuts.Count; index++)
            {
                var (from, to) = (cuts[index], cuts[index + 1]);
                var mode = modes.LastOrDefault(row => row.At <= from)?.Mode ?? initialMode;
                if (mode == RobotMode.Suspended) continue;
                var seconds = (to - from).TotalSeconds;
                observed += seconds;
                if (mode == RobotMode.Maintenance || faults.LastOrDefault(row => row.At <= from)?.Fault == true || offline.Any(range => range.From <= from && range.To >= to))
                    lost += seconds;
            }
            result[robot.Id] = new RobotAvailability(observed, lost);
        }
        return result;
    }

    private static RobotMode Mode(RobotState state) => state switch
    {
        RobotState.Maintenance => RobotMode.Maintenance, RobotState.Inactive => RobotMode.Suspended, _ => RobotMode.Working
    };

    private enum RobotMode { Working, Maintenance, Suspended }
    private sealed record Observation(Guid RobotId, DateTime At, bool? Fault, RobotMode Mode);
}
