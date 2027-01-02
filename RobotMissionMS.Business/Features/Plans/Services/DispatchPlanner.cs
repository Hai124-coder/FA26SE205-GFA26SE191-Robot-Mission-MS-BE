using RobotMissionMS.Business.Common;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>A robot of the floor. AvailableAt: when it can leave, null when it cannot work now or soon. Battery: what it has when it leaves.</summary>
public sealed record PlannerRobot(Guid Id, string Code, Guid TypeId, int Slots, string? Home, double SpeedMs, DateTime? AvailableAt, int Battery);

public sealed record PlannerMission(Guid Id, string Code, Guid RobotTypeId, string? Pickup, string Dest, MissionPriority Priority, DateTime? Deadline, DateTime CreatedAt, int Score)
{
    /// <summary>A mission with an appointment is not delivered before this. Null: as soon as possible.</summary>
    public DateTime? Earliest { get; init; }
    /// <summary>The robot the Operator chose for it.</summary>
    public Guid? RobotId { get; init; }
    /// <summary>It was sent before and came back to the queue.</summary>
    public bool Again { get; init; }
}

public sealed record PlannerSettings(DateTime Now, string Floor, int StopSeconds, int GraceSeconds, decimal Beta, IReadOnlyDictionary<MissionPriority, decimal> Weights,
    IReadOnlyDictionary<Guid, string> TypeNames, TripBattery Battery, IReadOnlyDictionary<MissionPriority, int> DueMinutes)
{
    /// <summary>A mission with an appointment arrives at most this many minutes before it.</summary>
    public int EarlyMinutes { get; init; } = 10;
    /// <summary>A free robot waits this long after the first order of its trip before it leaves.</summary>
    public int GatherSeconds { get; init; } = 15;

    /// <summary>When a mission should be delivered. Without an appointment it gets a time from its age and priority, so a mission that has
    /// waited long is not passed over for ever; one that came back to the queue goes before other NORMAL ones. Only for choosing: the lateness
    /// shown to people counts the appointment.</summary>
    public DateTime Due(PlannerMission mission) =>
        mission.Deadline ?? mission.CreatedAt.AddMinutes(DueMinutes[mission.Again ? MissionPriority.Urgent : mission.Priority]);
}

public sealed record PlannedTrip(Guid RobotId, string Pickup, IReadOnlyList<PlannerMission> Missions, double DistanceM, DateTime StartAt, DateTime PickupAt, DateTime Back);

/// <summary>RobotId null: the mission waits; WaitsForType null with no robot: its floor has no pickup point. ExpectedRobotId: who probably takes it later.</summary>
public sealed record PlannedDelivery(DateTime Done, Guid? RobotId, Guid? WaitsForType, Guid? ExpectedRobotId = null);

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
/// Planning for one floor (robots never change floor, BR-12), for the robots that may leave and those that are back soon. Times are estimates
/// for the dispatch screen; the robot is the truth once the trip runs. Objective: priority-weighted late minutes first, then Σ weight × delivery time + β × distance.
/// A robot gets no trip its battery does not last for (BR-12).
/// </summary>
public sealed class DispatchPlanner(PlannerSettings settings, IReadOnlyList<PlannerRobot> robots, IReadOnlyList<PlannerMission> pending, Func<string, string, double> distanceM,
    Func<string, string, bool>? reachable = null)
{
    private const int NextRound = 60, NoRobot = 7200;
    private readonly double now = 0;

    /// <summary>BR-15: one mission per trip, URGENT first (BR-09), then what the Operator gave to a robot, then the highest BR-07 score, to the
    /// robot of the right type that can leave first, then to the one whose home is nearest the pickup. An appointment is not met too early.</summary>
    public Dictionary<Guid, List<PlannerMission>> Fallback(IReadOnlyList<PlannerRobot> next)
    {
        var assign = next.ToDictionary(robot => robot.Id, _ => new List<PlannerMission>());
        var used = new HashSet<Guid>();
        foreach (var mission in pending.Where(mission => mission.Pickup is not null).OrderByDescending(mission => mission.Priority == MissionPriority.Urgent)
            .ThenByDescending(mission => mission.RobotId is not null).ThenByDescending(mission => mission.Score))
        {
            var robot = next.Where(robot => !used.Contains(robot.Id) && MayTake(robot, [], mission))
                .OrderBy(Start).ThenBy(robot => Distance(robot.Home ?? mission.Pickup!, mission.Pickup!)).FirstOrDefault();
            if (robot is null) continue;
            assign[robot.Id].Add(mission); used.Add(robot.Id);
        }
        return assign;
    }

    /// <summary>
    /// The simple way to compare a plan with: first come, first served. The whole queue in the order it came in, robots filled one after the other,
    /// stops in that order too.
    /// </summary>
    public PlanEvaluation FirstCome(IReadOnlyList<PlannerRobot> next)
    {
        var assign = next.ToDictionary(robot => robot.Id, _ => new List<PlannerMission>());
        foreach (var mission in pending.OrderBy(mission => mission.CreatedAt).ThenBy(mission => mission.Code, StringComparer.Ordinal))
            if (next.FirstOrDefault(robot => MayTake(robot, assign[robot.Id], mission)) is { } robot) assign[robot.Id].Add(mission);
        return Evaluate(assign, fixedOrder: true);
    }

    public PlanComparedWithFirstCome Compare(PlanEvaluation chosen, IReadOnlyList<PlannerRobot> next)
    {
        var first = FirstCome(next);
        // A later appointment waits in both ways: it says nothing about the choice.
        var open = pending.Where(mission => mission.Earliest is null || chosen.Deliveries[mission.Id].RobotId is not null || first.Deliveries[mission.Id].RobotId is not null)
            .Select(mission => mission.Id).ToList();
        int? Average(PlanEvaluation plan) => open.Count == 0 ? null : (int)Math.Round(open.Average(id => Seconds(plan.Deliveries[id].Done)));
        return new(Average(chosen), Average(first), chosen.Late, first.Late, chosen.Reasons.Count, first.Reasons.Count);
    }

    /// <summary>fits() of engine.js: type (BR-13), free slot (BR-11), a pickup point, and the pickup of the missions already on it (BR-10); and the
    /// robot the Operator chose.</summary>
    public static bool Fits(PlannerRobot robot, IReadOnlyList<PlannerMission> list, PlannerMission mission) =>
        mission.RobotTypeId == robot.TypeId && list.Count < robot.Slots && mission.Pickup is not null && (mission.RobotId is null || mission.RobotId == robot.Id)
        && (list.Count == 0 || list[0].Pickup == mission.Pickup);

    /// <summary>The robot can add the mission at the end of its trip: it fits, there is a way, the battery lasts and it does not arrive too early.</summary>
    private bool MayTake(PlannerRobot robot, IReadOnlyList<PlannerMission> list, PlannerMission mission) =>
        Fits(robot, list, mission) && CanReach(robot, mission) && robot.Battery >= BatteryNeeded(robot, [.. list, mission])
        && !TooEarly(mission, Run(robot, [.. list, mission]).Done[mission.Id]);

    /// <summary>Missions in this order do not reach an appointment before its time. The AI works with rounded numbers, hence two seconds of tolerance.</summary>
    public bool InTime(PlannerRobot robot, IReadOnlyList<PlannerMission> order)
    {
        if (order.Count == 0) return true;
        var run = Run(robot, order);
        return !order.Any(mission => TooEarly(mission, run.Done[mission.Id] + 2));
    }

    private bool TooEarly(PlannerMission mission, double done) => mission.Earliest is { } earliest && done < Seconds(earliest) - 1e-6;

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
    /// (all orders up to 5 missions). The order of the dictionary is the order of the trips.
    /// </summary>
    public PlanEvaluation Evaluate(IReadOnlyDictionary<Guid, List<PlannerMission>> assign, bool fixedOrder)
    {
        var result = new PlanEvaluation();
        var finish = now;
        var pool = new Dictionary<Guid, List<Slot>>();
        foreach (var robot in robots.Where(robot => !assign.ContainsKey(robot.Id) && robot.AvailableAt is not null))
            Pool(pool, robot).Add(new Slot(robot, Seconds(robot.AvailableAt!.Value)));
        foreach (var (robotId, missions) in assign)
        {
            var robot = robots.Single(value => value.Id == robotId);
            if (missions.Count == 0) { Pool(pool, robot).Add(new Slot(robot, Start(robot) + NextRound)); continue; }
            var best = fixedOrder ? Score(robot, missions) : BestOrder(robot, missions);
            result.Trips.Add(new PlannedTrip(robotId, missions[0].Pickup!, best.Run.Order, best.Run.Distance, At(Start(robot)), At(best.Run.PickupAt), At(best.Run.Back)));
            foreach (var mission in best.Run.Order) result.Deliveries[mission.Id] = new PlannedDelivery(At(best.Run.Done[mission.Id]), robotId, null);
            result.Late += best.Late; result.Sum += best.Sum; result.DistanceM += best.Run.Distance;
            finish = Math.Max(finish, best.Run.Back);
            Pool(pool, robot).Add(new Slot(robot, best.Run.Back));
        }

        var assigned = assign.Values.SelectMany(list => list).Select(mission => mission.Id).ToHashSet();
        foreach (var mission in pending.Where(mission => !assigned.Contains(mission.Id)).OrderByDescending(mission => Weight(mission.Priority)).ThenBy(settings.Due))
        {
            var slot = (pool.GetValueOrDefault(mission.RobotTypeId) ?? []).Where(value => mission.RobotId is null || value.Robot.Id == mission.RobotId).MinBy(value => value.Free);
            double done;
            if (slot is null || mission.Pickup is null) (done, slot) = (now + NoRobot, null);
            else
            {
                var go = Travel(slot.Robot, slot.Robot.Home ?? mission.Pickup, mission.Pickup) + Travel(slot.Robot, mission.Pickup, mission.Dest) + 2 * settings.StopSeconds;
                var start = Math.Max(slot.Free, mission.Earliest is { } earliest ? Seconds(earliest) - go : 0);
                done = start + go;
                // A later appointment does not keep the robot from other work before it.
                if (start <= slot.Free) slot.Free = done + Travel(slot.Robot, mission.Dest, slot.Robot.Home ?? mission.Dest);
            }
            result.Waiting.Add(mission.Id);
            result.Deliveries[mission.Id] = new PlannedDelivery(At(done), null, mission.Pickup is null ? null : mission.RobotTypeId, slot?.Robot.Id);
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
            return new(late, $"Chưa có {name} rảnh trên tầng {settings.Floor}. Sớm nhất giao lúc {VietnamTime.Clock(delivery.Done)}");
        }
        var robot = robots.Single(value => value.Id == robotId);
        var solo = Start(robot) + Travel(robot, robot.Home ?? mission.Pickup!, mission.Pickup!) + Travel(robot, mission.Pickup!, mission.Dest) + 2 * settings.StopSeconds;
        if (solo >= due + settings.GraceSeconds) return new(late, $"Giờ hẹn quá sát: đi riêng một chuyến cũng chỉ tới lúc {VietnamTime.Clock(At(solo))}");
        return new(late, "Đi chung chuyến để đơn gấp hơn tới kịp");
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
        : Math.Abs(a.Early - b.Early) > 1e-6 ? a.Early < b.Early
        : a.Overdue < b.Overdue - 1e-6 || Math.Abs(a.Overdue - b.Overdue) <= 1e-6 && a.Sum < b.Sum - 1e-6;

    /// <summary>runTrip(): home → pickup → departments in order (one stop per department in a row) → home.</summary>
    private TripRun Run(PlannerRobot robot, IReadOnlyList<PlannerMission> order)
    {
        var pickup = order[0].Pickup!; var home = robot.Home ?? pickup;
        var arrive = Start(robot) + Travel(robot, home, pickup);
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
        double late = 0, overdue = 0, sum = 0, early = 0;
        foreach (var mission in order)
        {
            if (mission.Earliest is { } earliest) early += Math.Max(0, Seconds(earliest) - run.Done[mission.Id]);
            var weight = Weight(mission.Priority);
            var over = weight * Math.Max(0, run.Done[mission.Id] - (Seconds(settings.Due(mission)) + settings.GraceSeconds)) / 60;
            if (mission.Deadline is not null) late += over;
            overdue += over;
            sum += weight * (run.Done[mission.Id] - now) / 60;
        }
        return new Scored(run, late, overdue, sum + (double)settings.Beta * run.Distance, settings.Battery.Lasts(robot.Battery, run.Distance), early);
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

    /// <summary>Seconds until the robot can leave.</summary>
    private double Start(PlannerRobot robot) => robot.AvailableAt is { } at ? Math.Max(now, Seconds(at)) : now;
    private double Distance(string from, string to) => from == to ? 0 : distanceM(from, to);
    private double Travel(PlannerRobot robot, string from, string to) => Distance(from, to) / (robot.SpeedMs > 0 ? robot.SpeedMs : 1);
    private double Weight(MissionPriority priority) => (double)(settings.Weights.GetValueOrDefault(priority, 1m) is > 0 and var weight ? weight : 1m);
    private double Seconds(DateTime at) => (at - settings.Now).TotalSeconds;
    // To the nearest millisecond, so that a time worked out from an appointment is that time and not a tick less.
    private DateTime At(double seconds)
    {
        var ticks = settings.Now.AddSeconds(seconds).Ticks + TimeSpan.TicksPerMillisecond / 2;
        return new DateTime(ticks - ticks % TimeSpan.TicksPerMillisecond, settings.Now.Kind);
    }

    private sealed class Slot(PlannerRobot robot, double free)
    {
        public PlannerRobot Robot { get; } = robot;
        public double Free { get; set; } = free;
    }

    private sealed record TripRun(IReadOnlyList<PlannerMission> Order, Dictionary<Guid, double> Done, double Distance, double PickupAt, double Back);
    /// <summary>Late: by the real deadlines, shown to people. Overdue: by the due time of every mission, to choose the order. Lasts: the battery is enough.
    /// Early: seconds before the time of an appointment.</summary>
    private sealed record Scored(TripRun Run, double Late, double Overdue, double Sum, bool Lasts, double Early);
}
