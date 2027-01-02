using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Everything the planner needs for one floor, read in one go each time the next trips are chosen.</summary>
public sealed class PlanningContext
{
    private const string StopKey = "Pickup.LoadingSeconds", GraceKey = "Scheduler.GraceSeconds", BetaKey = "Scheduler.DistanceBeta",
        MinBatteryKey = "Battery.MinDispatchPercent", NormalKey = "Scheduler.NormalWeight", UrgentKey = "Scheduler.UrgentWeight",
        EarlyKey = "Scheduler.EarlyMinutes", GatherKey = "Scheduler.GatherSeconds";
    private static readonly string[] Keys = [StopKey, GraceKey, BetaKey, MinBatteryKey, NormalKey, UrgentKey, EarlyKey, GatherKey, .. TripBattery.Keys];
    /// <summary>Minutes after which a mission without an appointment counts as due; optional settings (scripts 029, 031).</summary>
    private static readonly (MissionPriority Priority, string Key, int Minutes)[] DueKeys =
        [(MissionPriority.Normal, "Scheduler.NormalDueMinutes", 60), (MissionPriority.Urgent, "Scheduler.UrgentDueMinutes", 15)];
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
    /// <summary>Robots that have delivered everything and are on their way home, or that charge: their next trip is chosen already, they leave when they are ready.</summary>
    public required IReadOnlyList<PlannerRobot> Soon { get; init; }
    /// <summary>The robots a plan gives a trip to.</summary>
    public IReadOnlyList<PlannerRobot> Next => [.. Ready, .. Soon];
    /// <summary>PENDING and RESCHEDULED missions of the floor that the Operator does not hold back.</summary>
    public required IReadOnlyList<PlannerMission> Pending { get; init; }
    /// <summary>All of them, also those held back.</summary>
    public required IReadOnlyDictionary<Guid, Mission> Missions { get; init; }
    public required IReadOnlyDictionary<string, Guid> LocationsByNode { get; init; }
    public required MapRoutes Routes { get; init; }
    /// <summary>TypeCode of each robot type (MED_CART, …), as the AI scheduler names them.</summary>
    public required IReadOnlyDictionary<Guid, string> TypeCodes { get; init; }

    public DispatchPlanner Planner() => new(Settings, Robots, Pending, Routes.Distance, Routes.Reachable);

    public static bool IsReady(Robot robot, int minBattery) => robot.IsAvailableForWork() && robot.IsConnected && robot.Battery >= minBattery;

    /// <summary>Null when the settings are missing or invalid.</summary>
    public static async Task<PlanningContext?> LoadAsync(RobotMissionDbContext db, Zone zone, DateTime now, CancellationToken ct)
    {
        string[] keys = [.. Keys, .. DueKeys.Select(due => due.Key)];
        var values = await db.SystemSettings.AsNoTracking().Where(setting => keys.Contains(setting.Key)).ToDictionaryAsync(setting => setting.Key, setting => setting.Value, ct);
        if (!Int(values, StopKey, out var stop) || !Int(values, GraceKey, out var grace) || !Int(values, MinBatteryKey, out var minBattery)
            || !Number(values, BetaKey, out var beta) || !Number(values, NormalKey, out var normal) || !Number(values, UrgentKey, out var urgent))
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
            new Dictionary<MissionPriority, decimal> { [MissionPriority.Normal] = normal, [MissionPriority.Urgent] = urgent }, types,
            TripBattery.Read(values), DueKeys.ToDictionary(due => due.Priority, due => Int(values, due.Key, out var minutes) && minutes > 0 ? minutes : due.Minutes))
        {
            EarlyMinutes = Int(values, EarlyKey, out var early) ? early : 10, GatherSeconds = Int(values, GatherKey, out var gather) ? gather : 15
        };
        string? Node(Guid? location) => location is { } id && nodes.TryGetValue(id, out var node) ? node : null;
        var planned = robots.Select(robot =>
        {
            var home = Node(robot.HomeChargingStation?.LocationId);
            var speed = (double)(robot.RobotType.SpeedMs ?? 1m);
            var turn = NextTurn(robot, minBattery, settings, home, speed, trips.FirstOrDefault(trip => trip.RobotId == robot.Id), Node, routes);
            return (Robot: robot, Soon: turn is { Soon: true }, Planned: new PlannerRobot(robot.Id, robot.RobotCode, robot.RobotTypeId, robot.RobotType.Slots, home, speed, turn?.At,
                turn?.Battery ?? robot.Battery));
        }).ToList();
        var working = planned.Where(value => value.Planned.AvailableAt is not null).Select(value => value.Planned.Id).ToHashSet();
        return new PlanningContext
        {
            Zone = zone, Map = map, Settings = settings, MinBattery = minBattery, Routes = routes, TypeCodes = robotTypes.ToDictionary(type => type.Id, type => type.TypeCode),
            Robots = planned.Select(value => value.Planned).ToList(),
            Ready = planned.Where(value => IsReady(value.Robot, minBattery)).Select(value => value.Planned).ToList(),
            Soon = planned.Where(value => value.Soon).OrderBy(value => value.Planned.AvailableAt).Select(value => value.Planned).ToList(),
            Pending = missions.Where(mission => mission.HeldAt is null && Node(mission.ToLocationId) is not null)
                .Select(mission => new PlannerMission(mission.Id, mission.MissionCode, mission.MissionType.RobotTypeId, Node(mission.FromLocationId), Node(mission.ToLocationId)!,
                    mission.Priority, mission.DeadlineAt, mission.CreatedAt, QueuePriority.Score(mission, queue, now))
                {
                    // URGENT goes at once, also when somebody typed a time for it.
                    Earliest = mission.Priority != MissionPriority.Urgent && mission.DeadlineAt is { } due && due.AddMinutes(-settings.EarlyMinutes) is var earliest && earliest > now ? earliest : null,
                    // The robot the Operator chose is broken or off: any robot of the type may take it.
                    RobotId = mission.PinnedRobotId is { } chosen && working.Contains(chosen) ? chosen : null,
                    Again = mission.Status == MissionStatus.Rescheduled
                }).ToList(),
            Missions = missions.ToDictionary(mission => mission.Id),
            LocationsByNode = nodes.GroupBy(pair => pair.Value).ToDictionary(group => group.Key, group => group.First().Key)
        };
    }

    /// <summary>When the robot can leave, and with how much battery. Soon: it is on its way home with nothing left to deliver, or it charges.</summary>
    private sealed record Turn(DateTime At, bool Soon, int Battery);

    /// <summary>Null: it cannot work now or soon. A robot charges after every trip and leaves with 95 % (contract mqtt.md, section 4).</summary>
    private static Turn? NextTurn(Robot robot, int minBattery, PlannerSettings settings, string? home, double speed, Trip? trip, Func<Guid?, string?> node, MapRoutes routes)
    {
        if (!robot.IsConnected || robot.AwaitingFirstConnection || robot.SuspendRequestedAt is not null) return null;
        var now = settings.Now;
        double Charge(double battery) => Math.Max(0, (ChargedPercent - battery) / ChargePerSecond);
        switch (robot.State)
        {
            case RobotState.Available:
                // Brought back into service far from home: its trip is that much longer than one from the station.
                var away = home is null ? 0 : routes.Distance(routes.Start(home, robot.CurrentX, robot.CurrentY, home), home);
                return robot.Battery >= minBattery ? new Turn(now, false, robot.Battery - (int)Math.Ceiling(away * settings.Battery.PercentPerMeter)) : null;
            case RobotState.Charging: return new Turn(now.AddSeconds(Charge(robot.Battery)), true, Math.Max(robot.Battery, (int)ChargedPercent));
            case RobotState.OnTrip:
                if (trip is null) return new Turn(now, false, robot.Battery);
                var stops = trip.TripStops.OrderBy(value => value.Seq).ToList();
                var left = stops.Where(value => value.Status is not (TripStopStatus.Done or TripStopStatus.Skipped)).ToList();
                var behind = stops.LastOrDefault(value => value.DepartedAt is not null && !left.Contains(value));
                // The position is not known here: the time since it left the last stop says how far it is on its way.
                var driven = (now - (behind?.DepartedAt ?? trip.StartedAt ?? trip.DispatchedAt ?? now)).TotalSeconds * speed;
                string? at = node(behind?.LocationId) ?? home; double seconds = 0, metres = 0;
                foreach (var stop in left)
                {
                    if (stop is { Status: TripStopStatus.Arrived, ArrivedAt: { } arrived })
                    {
                        (at, driven) = (node(stop.LocationId) ?? at, 0);
                        seconds += Math.Max(0, settings.StopSeconds - (now - arrived).TotalSeconds);
                        continue;
                    }
                    Drive(node(stop.LocationId));
                    seconds += settings.StopSeconds;
                }
                Drive(home);
                return new Turn(now.AddSeconds(seconds + Charge(robot.Battery - metres * settings.Battery.PercentPerMeter)), left.Count == 0, (int)ChargedPercent);

                void Drive(string? to)
                {
                    var way = at is null || to is null ? 0 : Math.Max(0, routes.Distance(at, to) - driven);
                    (driven, metres, seconds, at) = (0, metres + way, seconds + way / speed, to ?? at);
                }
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
