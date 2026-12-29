using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Reports.DTOs;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Reports.Services;

/// <summary>SC-20, SC-21 and SC-23 of the Supervisor: pgDash, pgReport and pgPerf of engine.js over the database.</summary>
public interface ISupervisorReportService
{
    Task<DashboardOverview> GetDashboardAsync(DateTime now, CancellationToken cancellationToken = default);
    Task<SupervisorReportResult<OperationsReport>> GetOperationsAsync(OperationsReportQuery query, DateTime now, CancellationToken cancellationToken = default);
    Task<SupervisorReportResult<RobotPerformanceReport>> GetRobotPerformanceAsync(string? floor, DateTime now, CancellationToken cancellationToken = default);
}

public sealed class SupervisorReportService(RobotMissionDbContext db) : ISupervisorReportService
{
    public async Task<DashboardOverview> GetDashboardAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        var dayStart = VietnamTime.StartOfDay(now);
        var missions = (await OperationsMetrics.MissionsAsync(db, OperationsMetrics.OfDay(dayStart), cancellationToken)).OrderBy(mission => mission.CreatedAt).ToList();
        var done = missions.Where(mission => mission.Done).ToList();
        var withDeadline = done.Where(mission => mission.DeadlineAt is not null).ToList();
        var alerts = await db.Alerts.AsNoTracking().Where(alert => alert.CreatedAt >= dayStart || alert.Status != AlertStatus.Resolved).OrderBy(alert => alert.CreatedAt)
            .Select(alert => new { alert.AlertCode, alert.AlertType, Robot = alert.Robot == null ? null : alert.Robot.RobotCode, alert.CreatedAt, alert.Status })
            .ToListAsync(cancellationToken);
        var types = await db.MissionTypes.AsNoTracking().OrderBy(type => type.SortOrder).ThenBy(type => type.Code)
            .Select(type => new MissionTypeName(type.Code, type.Name)).ToListAsync(cancellationToken);
        var nowHour = VietnamTime.Local(now).Hour;
        var byHour = Enumerable.Range(DayStartHour, Math.Min(23, Math.Max(12, nowHour)) - DayStartHour + 1).Select(hour => new DashboardHour(hour,
            done.Where(mission => mission.CompletedAt is { } at && at >= dayStart && VietnamTime.Local(at).Hour == hour)
                .GroupBy(mission => mission.Type).ToDictionary(group => group.Key, group => group.Count()))).ToList();
        var trips = await db.Trips.AsNoTracking().Where(trip => (trip.Status == TripStatus.Dispatched || trip.Status == TripStatus.InProgress) && trip.Robot.DecommissionedAt == null)
            .Select(trip => new
            {
                trip.Robot.RobotCode, trip.Kind, trip.CreatedAt,
                Stop = trip.TripStops.Where(stop => stop.Status != TripStopStatus.Done && stop.Status != TripStopStatus.Skipped).OrderBy(stop => stop.Seq)
                    .Select(stop => stop.Location.Name).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        return new DashboardOverview(missions.Count, done.Count, missions.Count(mission => mission.Failed),
            missions.Count(mission => mission.Status is MissionStatus.Assigned or MissionStatus.InProgress),
            missions.Count(mission => mission.Status is MissionStatus.Pending or MissionStatus.Rescheduled), withDeadline.Count, withDeadline.Count(mission => mission.IsLate(now)),
            missions.Where(mission => !mission.Closed && !mission.Failed && mission.IsLate(now)).Select(mission => mission.Code).ToList(),
            alerts.Count, alerts.Where(alert => alert.Status != AlertStatus.Resolved).Select(alert => new DashboardIncident(alert.AlertCode, alert.AlertType, alert.Robot, alert.CreatedAt)).ToList(),
            types, byHour, nowHour,
            trips.GroupBy(trip => trip.RobotCode).Select(group => group.OrderByDescending(trip => trip.CreatedAt).First())
                .Select(trip => new DashboardRobotJob(trip.RobotCode, trip.Kind, trip.Stop)).ToList());
    }

    public async Task<SupervisorReportResult<OperationsReport>> GetOperationsAsync(OperationsReportQuery query, DateTime now, CancellationToken cancellationToken = default)
    {
        if (query.From is not { } from || query.To is not { } to || from > to) return SupervisorReportResult<OperationsReport>.Failure(SupervisorReportError.InvalidQuery);
        if (to.DayNumber - from.DayNumber + 1 > OperationsMetrics.MaxReportDays) return SupervisorReportResult<OperationsReport>.Failure(SupervisorReportError.RangeTooLarge);
        var floor = string.IsNullOrWhiteSpace(query.Floor) ? null : query.Floor.Trim();
        if (floor is not null && !await db.Zones.AnyAsync(zone => zone.Code == floor, cancellationToken))
            return SupervisorReportResult<OperationsReport>.Failure(SupervisorReportError.FloorNotFound);
        var (start, end) = (VietnamTime.StartOfDay(from), VietnamTime.StartOfDay(to.AddDays(1)));

        var missions = await OperationsMetrics.MissionsAsync(db, mission => mission.CreatedAt >= start && mission.CreatedAt < end
            && (floor == null || mission.Zone.Code == floor), cancellationToken);
        var plans = await db.DispatchPlans.AsNoTracking().Where(plan => plan.Status == DispatchPlanStatus.Released && plan.ReleasedAt >= start && plan.ReleasedAt < end
                && (floor == null || plan.Zone.Code == floor))
            .Select(plan => new
            {
                ReleasedAt = plan.ReleasedAt!.Value, plan.Source, plan.ManualEditCount, plan.EstimatedDistanceM, plan.BaselineDistanceM, plan.EstimatedDurationSec,
                plan.BaselineDurationSec, plan.LateMinutes, plan.BaselineLateMinutes
            })
            .ToListAsync(cancellationToken);
        var alerts = await db.Alerts.AsNoTracking().Where(alert => alert.CreatedAt >= start && alert.CreatedAt < end
                && (floor == null || (alert.Zone != null ? alert.Zone.Code : alert.Robot != null ? alert.Robot.Zone.Code : null) == floor))
            .Select(alert => new
            {
                alert.AlertType, alert.CreatedAt, Open = alert.Status != AlertStatus.Resolved, ClosedAt = alert.ResolvedAt ?? alert.AutoResolvedAt,
                By = alert.ResolvedByUser == null ? null : alert.ResolvedByUser.FullName
            }).ToListAsync(cancellationToken);
        var closed = alerts.Where(alert => !alert.Open && alert.ClosedAt is not null)
            .Select(alert => (alert.AlertType, alert.CreatedAt, alert.By, Seconds: Math.Max(0, (alert.ClosedAt!.Value - alert.CreatedAt).TotalSeconds))).ToList();

        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(offset => from.AddDays(offset)).Select(date =>
        {
            var mine = missions.Where(mission => Day(mission.CreatedAt) == date).ToList();
            var (done, failed) = (mine.Count(mission => mission.Done), mine.Count(mission => mission.Failed));
            var delivered = mine.Where(mission => mission.Delivery && mission.Done).ToList();
            var withDeadline = mine.Where(mission => mission.Done && mission.DeadlineAt is not null).ToList();
            var batches = plans.Where(plan => Day(plan.ReleasedAt) == date).ToList();
            var timed = batches.Where(plan => plan.EstimatedDurationSec is not null && plan.BaselineDurationSec is not null).ToList();
            var comparison = new PlanComparison(timed.Sum(plan => plan.EstimatedDurationSec!.Value), timed.Sum(plan => plan.BaselineDurationSec!.Value),
                Math.Round(batches.Sum(plan => (double)(plan.LateMinutes ?? 0)), 1), Math.Round(batches.Sum(plan => (double)(plan.BaselineLateMinutes ?? plan.LateMinutes ?? 0)), 1),
                Math.Round(batches.Sum(plan => (double)(plan.EstimatedDistanceM ?? 0))),
                Math.Round(batches.Sum(plan => (double)(plan.BaselineDistanceM ?? plan.EstimatedDistanceM ?? 0))));
            return new OperationsDay(date, mine.Count, mine.Count(mission => mission.Delivery), batches.Count, batches.Count(plan => plan.Source == DispatchPlanSource.Fallback),
                batches.Sum(plan => plan.ManualEditCount), batches.Count(plan => plan.ManualEditCount > 0), comparison, OperationsMetrics.Ratio(done, done + failed),
                delivered.Count == 0 ? null : delivered.Average(mission => (mission.DeliveredAt!.Value - mission.CreatedAt).TotalMinutes),
                withDeadline.Count, withDeadline.Count(mission => mission.IsLate(now)),
                closed.Count(alert => Day(alert.CreatedAt) == date) + alerts.Count(alert => alert.Open && Day(alert.CreatedAt) == date),
                alerts.Count(alert => alert.Open && Day(alert.CreatedAt) == date));
        }).ToList();

        var late = missions.Where(mission => mission.Delivery && mission.Done && mission.IsLate(now)).Select(mission => (Mission: mission, Cause: mission.LateCause(now))).ToList();
        var causes = OperationsMetrics.LateCauses.ToDictionary(cause => cause, cause => late.Count(item => item.Cause == cause));
        var departments = missions.Where(mission => mission.Delivery && mission.Done && mission.DestinationCode is not null).GroupBy(mission => mission.DestinationCode!)
            .Select(group =>
            {
                var lateHere = late.Where(item => item.Mission.DestinationCode == group.Key).ToList();
                var top = OperationsMetrics.LateCauses.OrderByDescending(cause => lateHere.Count(item => item.Cause == cause)).First();
                return new DepartmentLate(group.Key, group.First().DestinationName ?? group.Key, group.First().DestinationFloor ?? group.First().Floor, group.Count(), lateHere.Count, top);
            })
            .Where(department => department.Late > 0).OrderByDescending(department => department.Late).ThenByDescending(department => (double)department.Late / department.Delivered)
            .ToList();

        var byOperator = closed.Where(alert => alert.By is not null).ToList();
        var incidents = new IncidentSummary(closed.Count, byOperator.Count, closed.Count - byOperator.Count,
            byOperator.Count == 0 ? null : byOperator.Average(alert => alert.Seconds), byOperator.Count == 0 ? null : byOperator.Max(alert => alert.Seconds),
            byOperator.GroupBy(alert => alert.By!).Select(group => new OperatorIncidents(group.Key, group.Count(), group.Average(alert => alert.Seconds), group.Max(alert => alert.Seconds)))
                .OrderByDescending(item => item.Count).ToList(),
            byOperator.GroupBy(alert => alert.AlertType).Select(group => new IncidentTypeTime(group.Key, group.Count(), group.Average(alert => alert.Seconds)))
                .OrderByDescending(item => item.AverageSeconds).ToList());

        double? Weighted(Func<OperationsDay, double?> value, Func<OperationsDay, int> weight)
        {
            var known = days.Where(day => value(day) is not null).ToList();
            var total = known.Sum(weight);
            return total == 0 ? null : known.Sum(day => value(day)!.Value * weight(day)) / total;
        }
        var (batchCount, deadlineCount, lateCount) = (days.Sum(day => day.Batches), days.Sum(day => day.DeadlineCount), days.Sum(day => day.LateCount));
        var plansTotal = new PlanComparison(days.Sum(day => day.Plans.Seconds), days.Sum(day => day.Plans.BaselineSeconds), Math.Round(days.Sum(day => day.Plans.Late), 1),
            Math.Round(days.Sum(day => day.Plans.BaselineLate), 1), days.Sum(day => day.Plans.Distance), days.Sum(day => day.Plans.BaselineDistance));
        var totals = new OperationsTotals(days.Sum(day => day.Tasks), days.Sum(day => day.Deliveries), batchCount, days.Sum(day => day.Fallback), days.Sum(day => day.Adjustments),
            days.Sum(day => day.AdjustedBatches), plansTotal, Weighted(day => day.Completion, day => day.Tasks), Weighted(day => day.AverageMinutes, day => day.Deliveries),
            deadlineCount, lateCount, deadlineCount == 0 ? null : 1 - (double)lateCount / deadlineCount,
            OperationsMetrics.Ratio(days.Sum(day => day.Fallback), batchCount), OperationsMetrics.Ratio(days.Sum(day => day.AdjustedBatches), batchCount),
            days.Sum(day => day.Incidents), days.Sum(day => day.IncidentsOpen));
        return SupervisorReportResult<OperationsReport>.Success(new OperationsReport(from, to, days, totals, causes, departments, incidents));
    }

    public async Task<SupervisorReportResult<RobotPerformanceReport>> GetRobotPerformanceAsync(string? floor, DateTime now, CancellationToken cancellationToken = default)
    {
        floor = string.IsNullOrWhiteSpace(floor) || floor == "all" ? null : floor.Trim();
        if (floor is not null && !await db.Zones.AnyAsync(zone => zone.Code == floor && zone.IsActive, cancellationToken))
            return SupervisorReportResult<RobotPerformanceReport>.Failure(SupervisorReportError.FloorNotFound);
        var dayStart = VietnamTime.StartOfDay(now);
        var robots = await db.Robots.AsNoTracking().Where(robot => robot.DecommissionedAt == null && (floor == null || robot.Zone.Code == floor)).OrderBy(robot => robot.RobotCode)
            .Select(robot => new
            {
                robot.Id, robot.RobotCode, Type = robot.RobotType.TypeCode, TypeName = robot.RobotType.Name, Floor = robot.Zone.Code,
                Home = robot.HomeChargingStation == null ? null : robot.HomeChargingStation.Location.MapNodeCode
            }).ToListAsync(cancellationToken);
        var retired = await db.Robots.CountAsync(robot => robot.DecommissionedAt != null, cancellationToken);
        var ids = robots.Select(robot => robot.Id).ToList();
        var missions = await OperationsMetrics.MissionsAsync(db, OperationsMetrics.OfDay(dayStart), cancellationToken);
        var availability = await OperationsMetrics.AvailabilityAsync(db, ids, now, cancellationToken);
        var incidents = await db.Alerts.AsNoTracking().Where(alert => alert.RobotId != null && ids.Contains(alert.RobotId.Value)
                && (alert.CreatedAt >= dayStart || alert.Status != AlertStatus.Resolved))
            .Select(alert => new { RobotId = alert.RobotId!.Value, Open = alert.Status != AlertStatus.Resolved }).ToListAsync(cancellationToken);
        var trips = await db.Trips.AsNoTracking().Where(trip => ids.Contains(trip.RobotId) && trip.Status == TripStatus.Completed && trip.CompletedAt >= dayStart)
            .Select(trip => new { trip.Id, trip.RobotId, trip.PlanId, trip.MapVersionId, Stops = trip.TripStops.OrderBy(stop => stop.Seq).Select(stop => stop.Location.MapNodeCode).ToList() })
            .ToListAsync(cancellationToken);
        var distances = await DistancesAsync(trips.Select(trip => (trip.Id, trip.RobotId, trip.PlanId, trip.MapVersionId, trip.Stops,
            robots.First(robot => robot.Id == trip.RobotId).Home)).ToList(), cancellationToken);

        var rows = robots.Select(robot =>
        {
            var mine = missions.Where(mission => mission.RobotId == robot.Id).ToList();
            var work = RobotWork.Of(mine, now);
            var available = availability.GetValueOrDefault(robot.Id)?.Ratio;
            var finished = trips.Where(trip => trip.RobotId == robot.Id).ToList();
            var robotIncidents = incidents.Where(alert => alert.RobotId == robot.Id).ToList();
            return new RobotPerformance(robot.RobotCode, robot.Type, robot.TypeName, robot.Floor, work.Done, work.ByHuman, work.Failed, work.DeadlineCount, work.LateCount,
                work.Completion, work.OnTime, available, Math.Round(finished.Sum(trip => distances[trip.Id])), finished.Count,
                robotIncidents.Count, robotIncidents.Count(alert => alert.Open), OperationsMetrics.Score(work, available));
        }).ToList();

        var all = new RobotWork(rows.Sum(row => row.Done), rows.Sum(row => row.ByHuman), rows.Sum(row => row.Failed), rows.Sum(row => row.DeadlineCount), rows.Sum(row => row.LateCount));
        var watched = availability.Values.OfType<RobotAvailability>().ToList();
        var scored = rows.Where(row => row.Score is not null).ToList();
        var fleet = new FleetPerformance(scored.Count == 0 ? null : (int)Math.Round(scored.Average(row => row.Score!.Value), MidpointRounding.AwayFromZero), scored.Count,
            all.Done, all.ByHuman, all.Failed, all.DeadlineCount, all.LateCount, all.Completion, all.OnTime,
            new RobotAvailability(watched.Sum(item => item.ObservedSeconds), watched.Sum(item => item.LostSeconds)).Ratio);
        return SupervisorReportResult<RobotPerformanceReport>.Success(new RobotPerformanceReport(rows, fleet, retired));
    }

    /// <summary>
    /// Distance of finished trips: the planned length of the trip of the released plan, otherwise (schedules, reassignments) the shortest
    /// way station → stops → station on the map of the trip. The robots do not report the distance they drove.
    /// </summary>
    private async Task<Dictionary<Guid, double>> DistancesAsync(IReadOnlyList<(Guid Id, Guid RobotId, Guid? PlanId, Guid MapVersionId, List<string> Stops, string? Home)> trips,
        CancellationToken ct)
    {
        var planIds = trips.Where(trip => trip.PlanId is not null).Select(trip => trip.PlanId!.Value).Distinct().ToList();
        var planned = await db.DispatchPlanTrips.AsNoTracking().Where(trip => planIds.Contains(trip.PlanId))
            .Select(trip => new { trip.PlanId, trip.RobotId, trip.Seq, trip.EstimatedDistanceM }).ToListAsync(ct);
        var siblings = await db.Trips.AsNoTracking().Where(trip => trip.PlanId != null && planIds.Contains(trip.PlanId.Value))
            .Select(trip => new { trip.Id, PlanId = trip.PlanId!.Value, trip.RobotId, trip.CreatedAt }).ToListAsync(ct);
        var maps = new Dictionary<Guid, MapRoutes>();
        var result = new Dictionary<Guid, double>();
        foreach (var trip in trips)
        {
            if (trip.PlanId is { } planId)
            {
                var index = siblings.Where(other => other.PlanId == planId && other.RobotId == trip.RobotId).OrderBy(other => other.CreatedAt).ToList()
                    .FindIndex(other => other.Id == trip.Id);
                var match = planned.Where(other => other.PlanId == planId && other.RobotId == trip.RobotId).OrderBy(other => other.Seq).ElementAtOrDefault(index);
                if (match?.EstimatedDistanceM is { } length) { result[trip.Id] = (double)length; continue; }
            }
            if (!maps.TryGetValue(trip.MapVersionId, out var routes)) maps[trip.MapVersionId] = routes = await MapRoutes.LoadAsync(db, trip.MapVersionId, ct);
            var path = (trip.Home is null ? trip.Stops : trip.Stops.Prepend(trip.Home).Append(trip.Home)).ToList();
            result[trip.Id] = path.Zip(path.Skip(1)).Sum(leg => routes.Distance(leg.First, leg.Second));
        }
        return result;
    }

    private const int DayStartHour = 6;
    private static DateOnly Day(DateTime utc) => DateOnly.FromDateTime(VietnamTime.Local(utc).DateTime);
}
