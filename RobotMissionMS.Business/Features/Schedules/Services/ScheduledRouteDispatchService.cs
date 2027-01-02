using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Incidents;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Schedules.Services;

public enum ScheduledRouteDispatchResult { Created, NoEligibleRobot, MapNotPublished, InvalidSnapshot, AlreadyCreated, FloorMaintenance, NoRoute }

public sealed class ScheduledRouteDispatchService(RobotMissionDbContext db, IMissionRealtimePublisher? realtime = null, IActivityRealtimePublisher? activityRealtime = null)
{
    public async Task<ScheduledRouteDispatchResult> DispatchAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var run = await db.MissionScheduleRuns.Include(x => x.Schedule).ThenInclude(x => x.MissionType).Include(x => x.Schedule).ThenInclude(x => x.Zone)
            .SingleOrDefaultAsync(x => x.Id == runId, cancellationToken);
        if (run is null || run.Status == ScheduleRunStatus.MissionCreated) return ScheduledRouteDispatchResult.AlreadyCreated;

        Snapshot? snapshot;
        try { snapshot = JsonSerializer.Deserialize<Snapshot>(run.RouteSnapshot, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return ScheduledRouteDispatchResult.InvalidSnapshot; }
        if (snapshot?.Stops is not { Count: > 0 }) return ScheduledRouteDispatchResult.InvalidSnapshot;
        // D4: no new trip on a floor under maintenance; the run keeps waiting.
        if (run.Schedule.Zone.OperationMode != ZoneMode.Normal) return ScheduledRouteDispatchResult.FloorMaintenance;

        var requiredType = run.Schedule.MissionType.Code == "WASTE_COLLECTION" ? "WASTE_CART" : "CLEAN_BOT";
        var minimum = await db.MinDispatchBatteryAsync(cancellationToken);
        var candidates = await db.Robots.AsNoTracking().Where(x => x.ZoneId == run.Schedule.ZoneId && x.IsConnected
            && x.State == RobotState.Available && x.Battery >= minimum && x.RobotType.TypeCode == requiredType
            && !x.AwaitingFirstConnection && x.SuspendRequestedAt == null && x.DecommissionedAt == null)
            .OrderBy(x => x.RobotCode).Select(x => new { x.Id, x.Battery, x.CurrentX, x.CurrentY, Home = x.HomeChargingStation == null ? null : x.HomeChargingStation.Location.MapNodeCode })
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0) return ScheduledRouteDispatchResult.NoEligibleRobot;
        var map = await db.MapVersions.SingleOrDefaultAsync(x => x.ZoneId == run.Schedule.ZoneId && x.Status == MapVersionStatus.Published, cancellationToken);
        if (map is null) return ScheduledRouteDispatchResult.MapNotPublished;
        var codes = snapshot.Stops.Select(x => x.Code).ToList();
        var locations = await db.Locations.Where(x => x.ZoneId == run.Schedule.ZoneId && codes.Contains(x.Code) && x.IsActive).ToListAsync(cancellationToken);
        if (locations.Count != codes.Distinct().Count()) return ScheduledRouteDispatchResult.InvalidSnapshot;
        var routes = await MapRoutes.LoadAsync(db, map.Id, cancellationToken);
        var stopNodes = snapshot.Stops.OrderBy(x => x.Seq).Select(x => (x.Seq, locations.Single(l => l.Code == x.Code).MapNodeCode)).ToList();
        var ways = candidates.Select(x => (x.Id, x.Battery, x.Home, Start: routes.Start(x.Home, x.CurrentX, x.CurrentY, stopNodes[0].MapNodeCode)))
            .Select(x => (x.Id, x.Battery, Leg: RobotPaths.Build(routes, x.Start, stopNodes, x.Home), Distance: routes.Length([x.Start, .. stopNodes.Select(stop => stop.MapNodeCode), x.Home]))).Where(x => x.Leg is not null).ToList();
        if (ways.Count == 0) return ScheduledRouteDispatchResult.NoRoute;
        // BR-12: the battery lasts for the whole round. Otherwise the run waits, and the robot charges at its station.
        var battery = await TripBattery.LoadAsync(db, cancellationToken);
        var (robotId, _, leg, distance) = ways.FirstOrDefault(x => battery.Lasts(x.Battery, x.Distance));
        var robot = leg is null ? null : await db.LockRobotAsync(robotId, cancellationToken);
        if (robot is null || !robot.IsAvailableForWork() || !robot.IsConnected || robot.Battery < minimum || !battery.Lasts(robot.Battery, distance))
            return ScheduledRouteDispatchResult.NoEligibleRobot;

        var now = DateTime.UtcNow;
        var missionCode = "NV-" + await db.Database.SqlQuery<long>($"SELECT nextval('public.\"MissionCode_seq\"'::regclass) AS \"Value\"").SingleAsync(cancellationToken);
        var mission = new Mission { Id = Guid.NewGuid(), MissionCode = missionCode, MissionTypeId = run.Schedule.MissionTypeId,
            ZoneId = run.Schedule.ZoneId, ScheduleId = run.ScheduleId, ScheduledFor = run.ScheduledFor, Status = MissionStatus.Assigned,
            Priority = MissionPriority.Normal, CreatedAt = now, Note = $"Từ lịch {run.Schedule.ScheduleCode}" };
        var trip = new Trip { Id = Guid.NewGuid(), TripCode = await db.NextTripCodeAsync(cancellationToken), ZoneId = run.Schedule.ZoneId, RobotId = robot.Id,
            MapVersionId = map.Id, Kind = requiredType == "WASTE_CART" ? TripKind.Waste : TripKind.Clean, Status = TripStatus.Dispatched, CreatedAt = now, DispatchedAt = now };
        foreach (var stop in snapshot.Stops.OrderBy(x => x.Seq))
            trip.TripStops.Add(new TripStop { Id = Guid.NewGuid(), TripId = trip.Id, Seq = stop.Seq,
                LocationId = locations.Single(x => x.Code == stop.Code).Id, Action = TripStopAction.RoutePoint, Status = TripStopStatus.Pending });
        // The robot only moves once it gets the order (A6): it goes through the same outbox as a delivery.
        var commandId = Guid.NewGuid();
        var order = new
        {
            orderId = trip.TripCode, commandId, robotId = robot.RobotCode, mapVersionId = map.Id, issuedAt = new DateTimeOffset(now, TimeSpan.Zero),
            stops = snapshot.Stops.OrderBy(x => x.Seq).Select(x => new { seq = x.Seq, nodeId = locations.Single(l => l.Code == x.Code).MapNodeCode, action = "ROUTE_POINT", taskIds = new[] { mission.MissionCode } }).ToList(),
            path = leg!.Path, returnPath = leg.ReturnPath,
            compartments = Array.Empty<object>()
        };
        db.RobotCommandOutbox.Add(new RobotCommandOutbox
        {
            Id = commandId, CommandType = "DISPATCH_TRIP", RobotId = robot.Id, TripId = trip.Id, Topic = $"rmms/v1/{robot.RobotCode}/order",
            PayloadJson = JsonSerializer.Serialize(order), Status = RobotCommandOutboxStatus.Pending, AttemptCount = 0, NextAttemptAt = now, CreatedAt = now, UpdatedAt = now
        });
        mission.TripId = trip.Id; robot.State = RobotState.OnTrip; run.MissionId = mission.Id; run.Status = ScheduleRunStatus.MissionCreated;
        run.LastEvaluatedAt = now; run.CompletedAt = now;
        db.Missions.Add(mission); db.Trips.Add(trip);
        db.MissionStatusHistories.Add(new MissionStatusHistory { Id = Guid.NewGuid(), MissionId = mission.Id, ChangedAt = now,
            FromStatus = MissionStatus.Pending, ToStatus = MissionStatus.Assigned, Reason = "Scheduled route trip created." });
        db.ActivityLogs.Add(new ActivityLog { Timestamp = now, Action = "SCHEDULE_RUN_MISSION_CREATED", TargetObject = $"ScheduleRun:{run.Id:D}" });
        await db.SaveChangesAsync(cancellationToken);
        if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
        if (ownsTransaction && realtime is not null)
            await realtime.PublishTaskUpdatedAsync(run.Schedule.Zone.Code,
                new MissionRealtimeUpdate(mission.Id, "ASSIGNED", robot.Id, mission.SlotNo, "Scheduled route trip created."), cancellationToken);
        if (ownsTransaction && activityRealtime is not null)
            await activityRealtime.PublishAsync(run.Schedule.Zone.Code, new ActivityRealtimeEvent(now, "SCHEDULE_RUN_MISSION_CREATED", $"ScheduleRun:{run.Id:D}", null), cancellationToken);
        return ScheduledRouteDispatchResult.Created;
    }

    private sealed class Snapshot { public List<Stop>? Stops { get; init; } }
    private sealed class Stop { public int Seq { get; init; } public string Code { get; init; } = ""; }
}
