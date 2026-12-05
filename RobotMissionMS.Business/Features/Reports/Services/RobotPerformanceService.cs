using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Reports.DTOs;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Reports.Services;

public interface IRobotPerformanceService
{
    Task<RobotPerformanceResponse?> GetAsync(RobotPerformanceQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Per robot counts for SC-23, read from trips, missions, alerts and charging sessions. Null when the range is invalid.</summary>
public sealed class RobotPerformanceService(RobotMissionDbContext db) : IRobotPerformanceService
{
    public async Task<RobotPerformanceResponse?> GetAsync(RobotPerformanceQuery query, CancellationToken cancellationToken = default)
    {
        var start = query.From ?? DateTime.UtcNow.Date;
        var end = (query.To ?? start).Date.AddDays(1);
        if (end <= start || end - start > TimeSpan.FromDays(93)) return null;
        var floor = string.IsNullOrWhiteSpace(query.Floor) ? null : query.Floor.Trim();

        var robots = await db.Robots.AsNoTracking().Where(robot => robot.DecommissionedAt == null && (floor == null || robot.Zone.Code == floor))
            .OrderBy(robot => robot.RobotCode).Select(robot => new { robot.Id, robot.RobotCode, Type = robot.RobotType.TypeCode, Floor = robot.Zone.Code })
            .ToListAsync(cancellationToken);
        var ids = robots.Select(robot => robot.Id).ToList();

        var trips = await db.Trips.AsNoTracking().Where(trip => ids.Contains(trip.RobotId) && trip.CreatedAt >= start && trip.CreatedAt < end)
            .GroupBy(trip => trip.RobotId).Select(group => new { group.Key, Count = group.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var missions = await db.Missions.AsNoTracking()
            .Where(mission => mission.Trip != null && ids.Contains(mission.Trip.RobotId) && (mission.CompletedAt ?? mission.CreatedAt) >= start && (mission.CompletedAt ?? mission.CreatedAt) < end)
            .Select(mission => new { mission.Trip!.RobotId, mission.Status, mission.DeadlineAt, mission.CompletedAt }).ToListAsync(cancellationToken);
        var alerts = await db.Alerts.AsNoTracking().Where(alert => alert.RobotId != null && ids.Contains(alert.RobotId.Value) && alert.CreatedAt >= start && alert.CreatedAt < end)
            .Select(alert => new { RobotId = alert.RobotId!.Value, Open = alert.ResolvedAt == null && alert.AutoResolvedAt == null }).ToListAsync(cancellationToken);
        var charging = await db.ChargingSessions.AsNoTracking().Where(session => ids.Contains(session.RobotId) && session.QueuedAt >= start && session.QueuedAt < end)
            .GroupBy(session => session.RobotId).Select(group => new { group.Key, Count = group.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        var done = new[] { MissionStatus.Completed, MissionStatus.CompletedByHuman };
        var items = robots.Select(robot =>
        {
            var mine = missions.Where(mission => mission.RobotId == robot.Id).ToList();
            var ok = mine.Count(mission => done.Contains(mission.Status));
            var failed = mine.Count(mission => mission.Status == MissionStatus.DeliveryFailed);
            var withDeadline = mine.Where(mission => done.Contains(mission.Status) && mission.DeadlineAt != null && mission.CompletedAt != null).ToList();
            var onTime = withDeadline.Count(mission => mission.CompletedAt <= mission.DeadlineAt);
            var completion = Rate(ok, ok + failed);
            var onTimeRate = Rate(onTime, withDeadline.Count);
            var mineAlerts = alerts.Where(alert => alert.RobotId == robot.Id).ToList();
            return new RobotPerformanceItem(robot.RobotCode, robot.Type, robot.Floor, trips.GetValueOrDefault(robot.Id), ok, failed, completion,
                withDeadline.Count, onTime, onTimeRate, mineAlerts.Count, mineAlerts.Count(alert => alert.Open), charging.GetValueOrDefault(robot.Id), Score(completion, onTimeRate));
        }).ToList();
        return new RobotPerformanceResponse(start, end.AddDays(-1), items);
    }

    private static decimal? Rate(int part, int whole) => whole == 0 ? null : Math.Round((decimal)part / whole, 3);

    private static int? Score(decimal? completion, decimal? onTime)
    {
        var parts = new List<(decimal Value, decimal Weight)>();
        if (completion is { } c) parts.Add((c, 0.6m));
        if (onTime is { } t) parts.Add((t, 0.4m));
        return parts.Count == 0 ? null : (int)Math.Round(parts.Sum(p => p.Value * p.Weight) / parts.Sum(p => p.Weight) * 100);
    }
}
