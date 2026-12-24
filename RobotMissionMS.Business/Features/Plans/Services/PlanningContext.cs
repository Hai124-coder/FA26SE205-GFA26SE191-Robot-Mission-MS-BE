using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Everything the planner needs for one floor, read in one go before a draft is made or recomputed.</summary>
public sealed class PlanningContext
{
    private const string StopKey = "Pickup.LoadingSeconds", GraceKey = "Scheduler.GraceSeconds", BetaKey = "Scheduler.DistanceBeta",
        MinBatteryKey = "Battery.MinDispatchPercent", NormalKey = "Scheduler.NormalWeight", HighKey = "Scheduler.HighWeight", UrgentKey = "Scheduler.UrgentWeight";
    private static readonly string[] Keys = [StopKey, GraceKey, BetaKey, MinBatteryKey, NormalKey, HighKey, UrgentKey, .. TripBattery.Keys];
    /// <summary>Minutes after which a mission without a deadline counts as due; optional settings (script 029).</summary>
    private static readonly (MissionPriority Priority, string Key, int Minutes)[] DueKeys =
        [(MissionPriority.Normal, "Scheduler.NormalDueMinutes", 180), (MissionPriority.High, "Scheduler.HighDueMinutes", 60), (MissionPriority.Urgent, "Scheduler.UrgentDueMinutes", 15)];
    /// <summary>The robot charges 1 % per second and is free again at 95 % (contract mqtt.md, section 4).</summary>
    private const double ChargePerSecond = 1, ChargedPercent = 95;

    public required Zone Zone { get; init; }
    public required MapVersion? Map { get; init; }
    public required PlannerSettings Settings { get; init; }
    public required int MinBattery { get; init; }
    /// <summary>Robots of the floor in the order of the frontend, with home location and availability.</summary>
    public required IReadOnlyList<PlannerRobot> Robots { get; init; }
    /// <summary>Robots that may get a trip now: AVAILABLE, connected, not suspended, battery at least the dispatch minimum.</summary>
    public required IReadOnlyList<PlannerRobot> Ready { get; init; }
    /// <summary>PENDING and RESCHEDULED missions of the floor.</summary>
    public required IReadOnlyList<PlannerMission> Pending { get; init; }
    public required IReadOnlyDictionary<Guid, Mission> Missions { get; init; }
    public required IReadOnlyDictionary<string, Guid> LocationsByNode { get; init; }
    public required MapRoutes Routes { get; init; }
    /// <summary>TypeCode of each robot type (MED_CART, …), as the AI scheduler names them.</summary>
    public required IReadOnlyDictionary<Guid, string> TypeCodes { get; init; }

    public DispatchPlanner Planner() => new(Settings, Robots, Pending, Routes.Distance, Routes.Reachable);

    /// <summary>The same context after the priority of one mission changed, without reading the database again.</summary>
    public PlanningContext WithPriority(Guid missionId, MissionPriority priority) => new()
    {
        Zone = Zone, Map = Map, Settings = Settings, MinBattery = MinBattery, Robots = Robots, Ready = Ready, Missions = Missions, LocationsByNode = LocationsByNode, Routes = Routes,
        TypeCodes = TypeCodes,
        Pending = Pending.Select(mission => mission.Id == missionId ? mission with { Priority = priority } : mission).ToList()
    };

    public static bool IsReady(Robot robot, int minBattery) => robot.IsAvailableForWork() && robot.IsConnected && robot.Battery >= minBattery;

    /// <summary>Null when the settings are missing or invalid.</summary>
    public static async Task<PlanningContext?> LoadAsync(RobotMissionDbContext db, Zone zone, DateTime now, CancellationToken ct)
    {
        string[] keys = [.. Keys, .. DueKeys.Select(due => due.Key)];
        var values = await db.SystemSettings.AsNoTracking().Where(setting => keys.Contains(setting.Key)).ToDictionaryAsync(setting => setting.Key, setting => setting.Value, ct);
        if (!Int(values, StopKey, out var stop) || !Int(values, GraceKey, out var grace) || !Int(values, MinBatteryKey, out var minBattery)
            || !Number(values, BetaKey, out var beta) || !Number(values, NormalKey, out var normal) || !Number(values, HighKey, out var high) || !Number(values, UrgentKey, out var urgent))
            return null;
        QueuePrioritySettings queue;
        try { queue = await QueuePriority.LoadAsync(db, ct); }
        catch (InvalidOperationException) { return null; }

        var map = await db.MapVersions.AsNoTracking().SingleOrDefaultAsync(version => version.ZoneId == zone.Id && version.Status == MapVersionStatus.Published, ct);
        var routes = await MapRoutes.LoadAsync(db, map?.Id, ct);
        var nodes = await db.Locations.AsNoTracking().Where(location => location.ZoneId == zone.Id).ToDictionaryAsync(location => location.Id, location => location.MapNodeCode, ct);
        var robotTypes = await db.RobotTypes.AsNoTracking().ToListAsync(ct);
        var types = robotTypes.ToDictionary(type => type.Id, type => type.Name);
        var robots = await db.Robots.AsNoTracking().Include(robot => robot.RobotType).Include(robot => robot.HomeChargingStation)
            .Where(robot => robot.ZoneId == zone.Id && robot.DecommissionedAt == null)
            .OrderBy(robot => robot.RobotType.SortOrder).ThenBy(robot => robot.RobotCode).ToListAsync(ct);
        var trips = await db.Trips.AsNoTracking().Include(trip => trip.TripStops)
            .Where(trip => trip.ZoneId == zone.Id && (trip.Status == TripStatus.Dispatched || trip.Status == TripStatus.InProgress))
            .ToListAsync(ct);
        var missions = await db.Missions.AsNoTracking().Include(mission => mission.MissionType)
            .Where(mission => mission.ZoneId == zone.Id && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled))
            .ToListAsync(ct);

        var settings = new PlannerSettings(now, zone.Code, stop, grace, beta,
            new Dictionary<MissionPriority, decimal> { [MissionPriority.Normal] = normal, [MissionPriority.High] = high, [MissionPriority.Urgent] = urgent }, types,
            TripBattery.Read(values), DueKeys.ToDictionary(due => due.Priority, due => Int(values, due.Key, out var minutes) && minutes > 0 ? minutes : due.Minutes));
        string? Node(Guid? location) => location is { } id && nodes.TryGetValue(id, out var node) ? node : null;
        var planned = robots.Select(robot =>
        {
            var home = Node(robot.HomeChargingStation?.LocationId);
            var speed = (double)(robot.RobotType.SpeedMs ?? 1m);
            var available = Availability(robot, minBattery, now, stop, home, speed, trips.FirstOrDefault(trip => trip.RobotId == robot.Id), Node, routes);
            return (Robot: robot, Planned: new PlannerRobot(robot.Id, robot.RobotCode, robot.RobotTypeId, robot.RobotType.Slots, home, speed, available, robot.Battery));
        }).ToList();
        return new PlanningContext
        {
            Zone = zone, Map = map, Settings = settings, MinBattery = minBattery, Routes = routes, TypeCodes = robotTypes.ToDictionary(type => type.Id, type => type.TypeCode),
            Robots = planned.Select(value => value.Planned).ToList(),
            Ready = planned.Where(value => IsReady(value.Robot, minBattery)).Select(value => value.Planned).ToList(),
            Pending = missions.Where(mission => Node(mission.ToLocationId) is not null)
                .Select(mission => new PlannerMission(mission.Id, mission.MissionCode, mission.MissionType.RobotTypeId, Node(mission.FromLocationId), Node(mission.ToLocationId)!,
                    mission.Priority, mission.DeadlineAt, mission.CreatedAt, QueuePriority.Score(mission, queue, now))).ToList(),
            Missions = missions.ToDictionary(mission => mission.Id),
            LocationsByNode = nodes.GroupBy(pair => pair.Value).ToDictionary(group => group.Key, group => group.First().Key)
        };
    }

    /// <summary>availAt() of engine.js: when the robot can start a new trip; null when it cannot work now.</summary>
    private static DateTime? Availability(Robot robot, int minBattery, DateTime now, int stop, string? home, double speed, Trip? trip,
        Func<Guid?, string?> node, MapRoutes routes)
    {
        if (!robot.IsConnected || robot.AwaitingFirstConnection || robot.SuspendRequestedAt is not null) return null;
        switch (robot.State)
        {
            case RobotState.Available: return robot.Battery >= minBattery ? now : null;
            case RobotState.Charging: return now.AddSeconds(Math.Max(0, (ChargedPercent - robot.Battery) / ChargePerSecond));
            case RobotState.OnTrip:
                if (trip is null) return now;
                // The position on the way is not known here: the robot is counted as standing at its current stop.
                var left = trip.TripStops.OrderBy(value => value.Seq).Where(value => value.Status is not (TripStopStatus.Done or TripStopStatus.Skipped)).ToList();
                var seconds = 0d; string? at = null;
                foreach (var value in left)
                {
                    var next = node(value.LocationId);
                    if (at is not null && next is not null) seconds += routes.Distance(at, next) / speed;
                    seconds += stop; at = next ?? at;
                }
                if (at is not null && home is not null) seconds += routes.Distance(at, home) / speed;
                return now.AddSeconds(seconds);
            default: return null;
        }
    }

    private static bool Int(IReadOnlyDictionary<string, string> values, string key, out int value)
    {
        value = 0;
        return values.TryGetValue(key, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 0;
    }

    private static bool Number(IReadOnlyDictionary<string, string> values, string key, out decimal value)
    {
        value = 0;
        return values.TryGetValue(key, out var text) && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value) && value >= 0;
    }
}
