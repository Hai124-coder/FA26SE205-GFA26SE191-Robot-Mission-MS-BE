using RobotMissionMS.Business.Common;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>A robot of the floor. AvailableAt null: it cannot take work now or soon (engine.js availAt).</summary>
public sealed record PlannerRobot(Guid Id, string Code, Guid TypeId, int Slots, string? Home, double SpeedMs, DateTime? AvailableAt, int Battery);

public sealed record PlannerMission(Guid Id, string Code, Guid RobotTypeId, string? Pickup, string Dest, MissionPriority Priority, DateTime? Deadline, DateTime CreatedAt, int Score);

public sealed record PlannerSettings(DateTime Now, string Floor, int StopSeconds, int GraceSeconds, decimal Beta, IReadOnlyDictionary<MissionPriority, decimal> Weights,
    IReadOnlyDictionary<Guid, string> TypeNames, TripBattery Battery, IReadOnlyDictionary<MissionPriority, int> DueMinutes)
{
    /// <summary>When a mission should be delivered. Without a deadline of its own it gets one from its age and priority, so a mission that has
    /// waited long is not passed over for ever. Only for choosing: the lateness shown to people counts the real deadline.</summary>
    public DateTime Due(PlannerMission mission) => mission.Deadline ?? mission.CreatedAt.AddMinutes(DueMinutes[mission.Priority]);
}

public sealed record PlannedTrip(Guid RobotId, string Pickup, IReadOnlyList<PlannerMission> Missions, double DistanceM, DateTime PickupAt, DateTime Back);

/// <summary>RobotId null: the mission waits; WaitsForType null with no robot: its floor has no pickup point.</summary>
public sealed record PlannedDelivery(DateTime Done, Guid? RobotId, Guid? WaitsForType);

public sealed record PlannedReason(int LateMinutes, string Why);

public sealed class PlanEvaluation
{
    public List<PlannedTrip> Trips { get; } = [];
    public List<Guid> Waiting { get; } = [];
    public Dictionary<Guid, PlannedDelivery> Deliveries { get; } = [];
    public Dictionary<Guid, PlannedReason> Reasons { get; } = [];
    public double Late { get; set; }
    public double Sum { get; set; }
    public double DistanceM { get; set; }
    public DateTime Finish { get; set; }
}

/// <summary>
/// Planning of engine.js for one floor (robots never change floor, BR-12). Times are estimates for the plan screen; the robot is
/// the truth once the trip runs. Objective: priority-weighted late minutes first, then Σ weight × delivery time + β × distance.
/// A robot gets no trip its battery does not last for (BR-12).
/// </summary>
public sealed class DispatchPlanner(PlannerSettings settings, IReadOnlyList<PlannerRobot> robots, IReadOnlyList<PlannerMission> pending, Func<string, string, double> distanceM,
    Func<string, string, bool>? reachable = null)
{
    private const int NextRound = 600, NoRobot = 7200;
    private readonly double now = 0;

    /// <summary>BR-15: one mission per trip, URGENT first (BR-09), then the highest BR-07 score, to the free robot of the right type whose home is
    /// nearest the pickup.</summary>
    public Dictionary<Guid, List<PlannerMission>> Fallback(IReadOnlyList<PlannerRobot> ready)
    {
        var assign = ready.ToDictionary(robot => robot.Id, _ => new List<PlannerMission>());
        var used = new HashSet<Guid>();
        foreach (var mission in pending.Where(mission => mission.Pickup is not null).OrderByDescending(mission => mission.Priority == MissionPriority.Urgent)
            .ThenByDescending(mission => mission.Score))
        {
            var robot = ready.Where(robot => !used.Contains(robot.Id) && robot.TypeId == mission.RobotTypeId && CanReach(robot, mission)
                    && robot.Battery >= BatteryNeeded(robot, [mission]))
                .OrderBy(robot => Distance(robot.Home ?? mission.Pickup!, mission.Pickup!)).FirstOrDefault();
            if (robot is null) continue;
            assign[robot.Id].Add(mission); used.Add(robot.Id);
        }
        return assign;
    }

    /// <summary>
    /// The simple way to compare a plan with: its missions in the order they were created, robots filled one after the other. Only the missions
    /// the plan carries, because the finish and the distance of two plans say something only for the same missions. What finds no room in the first
    /// round goes in a trip of its own as soon as a robot is back.
    /// </summary>
    public PlanEvaluation Baseline(IReadOnlyList<PlannerRobot> ready, PlanEvaluation plan)
    {
        var carried = plan.Trips.SelectMany(trip => trip.Missions).Select(mission => mission.Id).ToHashSet();
        var assign = ready.ToDictionary(robot => robot.Id, _ => new List<PlannerMission>());
        foreach (var mission in pending.Where(mission => carried.Contains(mission.Id)).OrderBy(mission => mission.Code, StringComparer.Ordinal))
            if (ready.FirstOrDefault(robot => Fits(robot, assign[robot.Id], mission) && CanReach(robot, mission)
                && robot.Battery >= BatteryNeeded(robot, [.. assign[robot.Id], mission])) is { } robot) assign[robot.Id].Add(mission);
        return Evaluate(assign, fixedOrder: true, carried);
    }

    /// <summary>fits() of engine.js: type (BR-13), free slot (BR-11), a pickup point, and the pickup of the missions already on it (BR-10).</summary>
    public static bool Fits(PlannerRobot robot, IReadOnlyList<PlannerMission> list, PlannerMission mission) =>
        mission.RobotTypeId == robot.TypeId && list.Count < robot.Slots && mission.Pickup is not null
        && (list.Count == 0 || list[0].Pickup == mission.Pickup);

    /// <summary>D3: with a locked edge the robot must still get from home to the pickup, to the department and back.</summary>
    public bool CanReach(PlannerRobot robot, PlannerMission mission)
    {
        if (reachable is null || mission.Pickup is null) return true;
        var home = robot.Home ?? mission.Pickup;
        return reachable(home, mission.Pickup) && reachable(mission.Pickup, mission.Dest) && reachable(mission.Dest, home);
    }

    /// <summary>Battery the robot must have to carry these missions and come home, with the shortest order of the stops (BR-12).</summary>
    public int BatteryNeeded(PlannerRobot robot, IReadOnlyList<PlannerMission> missions) =>
        settings.Battery.Needed(Orders(missions.ToList()).Min(order => Run(robot, order).Distance));

    /// <summary>
    /// evaluate() and reasonFor() of engine.js. With fixedOrder the stops keep the given order, otherwise the best order is searched
    /// (all orders up to 5 missions). The order of the dictionary is the order of the trips. Missions of secondRound that got no trip count
    /// for the finish and the distance with a trip of their own.
    /// </summary>
    public PlanEvaluation Evaluate(IReadOnlyDictionary<Guid, List<PlannerMission>> assign, bool fixedOrder, IReadOnlySet<Guid>? secondRound = null)
    {
        var result = new PlanEvaluation();
        var finish = now;
        var pool = new Dictionary<Guid, List<Slot>>();
        foreach (var robot in robots.Where(robot => !assign.ContainsKey(robot.Id) && robot.AvailableAt is not null))
            Pool(pool, robot).Add(new Slot(robot, Seconds(robot.AvailableAt!.Value)));
        foreach (var (robotId, missions) in assign)
        {
            var robot = robots.Single(value => value.Id == robotId);
            if (missions.Count == 0) { Pool(pool, robot).Add(new Slot(robot, now + NextRound)); continue; }
            var best = fixedOrder ? Score(robot, missions) : BestOrder(robot, missions);
            result.Trips.Add(new PlannedTrip(robotId, missions[0].Pickup!, best.Run.Order, best.Run.Distance, At(best.Run.PickupAt), At(best.Run.Back)));
            foreach (var mission in best.Run.Order) result.Deliveries[mission.Id] = new PlannedDelivery(At(best.Run.Done[mission.Id]), robotId, null);
            result.Late += best.Late; result.Sum += best.Sum; result.DistanceM += best.Run.Distance;
            finish = Math.Max(finish, best.Run.Back);
            Pool(pool, robot).Add(new Slot(robot, best.Run.Back));
        }

        var assigned = assign.Values.SelectMany(list => list).Select(mission => mission.Id).ToHashSet();
        foreach (var mission in pending.Where(mission => !assigned.Contains(mission.Id)).OrderByDescending(mission => Weight(mission.Priority)).ThenBy(settings.Due))
        {
            var slots = pool.GetValueOrDefault(mission.RobotTypeId) ?? [];
            double done;
            if (slots.Count == 0 || mission.Pickup is null) done = now + NoRobot;
            else
            {
                var slot = slots.OrderBy(value => value.Free).First();
                done = slot.Free + Travel(slot.Robot, slot.Robot.Home ?? mission.Pickup, mission.Pickup) + Travel(slot.Robot, mission.Pickup, mission.Dest) + 2 * settings.StopSeconds;
                slot.Free = done + Travel(slot.Robot, mission.Dest, slot.Robot.Home ?? mission.Dest);
                if (secondRound?.Contains(mission.Id) == true)
                {
                    finish = Math.Max(finish, slot.Free);
                    result.DistanceM += Run(slot.Robot, [mission]).Distance;
                }
            }
            result.Waiting.Add(mission.Id);
            result.Deliveries[mission.Id] = new PlannedDelivery(At(done), null, mission.Pickup is null ? null : mission.RobotTypeId);
            var weight = Weight(mission.Priority);
            if (mission.Deadline is { } deadline) result.Late += weight * Math.Max(0, done - (Seconds(deadline) + settings.GraceSeconds)) / 60;
            result.Sum += weight * (done - now) / 60;
        }
        result.Finish = At(finish);
        foreach (var mission in pending)
            if (Reason(mission, result) is { } reason) result.Reasons[mission.Id] = reason;
        return result;
    }

    private PlannedReason? Reason(PlannerMission mission, PlanEvaluation plan)
    {
        if (mission.Deadline is not { } deadline || !plan.Deliveries.TryGetValue(mission.Id, out var delivery)) return null;
        var done = Seconds(delivery.Done); var due = Seconds(deadline);
        if (done < due + settings.GraceSeconds) return null;
        var late = (int)Math.Ceiling((done - due) / 60);
        if (delivery.RobotId is not { } robotId)
        {
            if (delivery.WaitsForType is not { } type) return new(late, $"Tầng {settings.Floor} chưa có điểm lấy hàng cho loại nhiệm vụ này (BR-04)");
            var name = settings.TypeNames.GetValueOrDefault(type, "robot").ToLowerInvariant();
            if (robots.All(robot => robot.TypeId != type)) return new(late, $"Tầng {settings.Floor} chưa có {name}");
            return new(late, $"Không còn {name} rảnh trên tầng {settings.Floor}. Sớm nhất giao lúc {VietnamTime.Clock(delivery.Done)}");
        }
        var robot = robots.Single(value => value.Id == robotId);
        var solo = now + Travel(robot, robot.Home ?? mission.Pickup!, mission.Pickup!) + Travel(robot, mission.Pickup!, mission.Dest) + 2 * settings.StopSeconds;
        if (solo >= due + settings.GraceSeconds) return new(late, $"Hạn quá sát: đi riêng một chuyến cũng chỉ tới lúc {VietnamTime.Clock(At(solo))}");
        return new(late, "Đi chung chuyến để giữ đúng hạn cho đơn gấp hơn");
    }

    private Scored BestOrder(PlannerRobot robot, List<PlannerMission> missions)
    {
        Scored? best = null;
        foreach (var order in Orders(missions))
        {
            var scored = Score(robot, order);
            if (best is null || Better(scored, best)) best = scored;
        }
        return best!;
    }

    /// <summary>The orders to choose from: all of them up to 5 missions, otherwise the given one and the one by due time.</summary>
    private List<List<PlannerMission>> Orders(List<PlannerMission> missions) => missions.Count <= 5 ? Permutations(missions)
        : [missions, missions.OrderBy(settings.Due).ThenByDescending(mission => Weight(mission.Priority)).ToList()];

    private static bool Better(Scored a, Scored b) => a.Lasts != b.Lasts ? a.Lasts
        : a.Overdue < b.Overdue - 1e-6 || Math.Abs(a.Overdue - b.Overdue) <= 1e-6 && a.Sum < b.Sum - 1e-6;

    /// <summary>runTrip(): home → pickup → departments in order (one stop per department in a row) → home.</summary>
    private TripRun Run(PlannerRobot robot, IReadOnlyList<PlannerMission> order)
    {
        var pickup = order[0].Pickup!; var home = robot.Home ?? pickup;
        var arrive = now + Travel(robot, home, pickup);
        var time = arrive + settings.StopSeconds;
        var distance = Distance(home, pickup); var previous = pickup;
        var done = new Dictionary<Guid, double>();
        foreach (var mission in order)
        {
            if (mission.Dest != previous) { time += Travel(robot, previous, mission.Dest) + settings.StopSeconds; distance += Distance(previous, mission.Dest); }
            done[mission.Id] = time; previous = mission.Dest;
        }
        return new TripRun(order, done, distance + Distance(previous, home), arrive, time + Travel(robot, previous, home));
    }

    private Scored Score(PlannerRobot robot, IReadOnlyList<PlannerMission> order)
    {
        var run = Run(robot, order);
        double late = 0, overdue = 0, sum = 0;
        foreach (var mission in order)
        {
            var weight = Weight(mission.Priority);
            var over = weight * Math.Max(0, run.Done[mission.Id] - (Seconds(settings.Due(mission)) + settings.GraceSeconds)) / 60;
            if (mission.Deadline is not null) late += over;
            overdue += over;
            sum += weight * (run.Done[mission.Id] - now) / 60;
        }
        return new Scored(run, late, overdue, sum + (double)settings.Beta * run.Distance, settings.Battery.Lasts(robot.Battery, run.Distance));
    }

    private static List<List<PlannerMission>> Permutations(List<PlannerMission> items)
    {
        if (items.Count <= 1) return [items.ToList()];
        var result = new List<List<PlannerMission>>();
        for (var i = 0; i < items.Count; i++)
        {
            var rest = items.Where((_, index) => index != i).ToList();
            foreach (var tail in Permutations(rest)) result.Add([items[i], .. tail]);
        }
        return result;
    }

    private static List<Slot> Pool(Dictionary<Guid, List<Slot>> pool, PlannerRobot robot) =>
        pool.TryGetValue(robot.TypeId, out var slots) ? slots : pool[robot.TypeId] = [];

    private double Distance(string from, string to) => from == to ? 0 : distanceM(from, to);
    private double Travel(PlannerRobot robot, string from, string to) => Distance(from, to) / (robot.SpeedMs > 0 ? robot.SpeedMs : 1);
    private double Weight(MissionPriority priority) => (double)(settings.Weights.GetValueOrDefault(priority, 1m) is > 0 and var weight ? weight : 1m);
    private double Seconds(DateTime at) => (at - settings.Now).TotalSeconds;
    private DateTime At(double seconds) => settings.Now.AddSeconds(seconds);

    private sealed class Slot(PlannerRobot robot, double free)
    {
        public PlannerRobot Robot { get; } = robot;
        public double Free { get; set; } = free;
    }

    private sealed record TripRun(IReadOnlyList<PlannerMission> Order, Dictionary<Guid, double> Done, double Distance, double PickupAt, double Back);
    /// <summary>Late: by the real deadlines, shown to people. Overdue: by the due time of every mission, to choose the order. Lasts: the battery is enough.</summary>
    private sealed record Scored(TripRun Run, double Late, double Overdue, double Sum, bool Lasts);
}
