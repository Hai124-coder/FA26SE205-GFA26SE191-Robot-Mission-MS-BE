using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>What a choice is compared with: first come, first served, for the same queue and the same robots.</summary>
public sealed class PlanComparisonTests
{
    private static readonly Guid Cart = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 28, 2, 0, 0, DateTimeKind.Utc);
    // One corridor, metres from its start. Robots drive 1 m/s and stop 30 seconds at a place.
    private static readonly Dictionary<string, double> Corridor = new() { ["HOME"] = 0, ["PHARMACY"] = 10, ["STORE"] = 20, ["A"] = 30, ["B"] = 50, ["C"] = 70 };

    private static PlannerRobot Robot(string code, int slots) => new(Guid.NewGuid(), code, Cart, slots, "HOME", 1, Now, 100);
    private static PlannerMission Mission(string code, string dest, string pickup = "PHARMACY", int? dueInSeconds = null, MissionPriority priority = MissionPriority.Normal) =>
        new(Guid.NewGuid(), code, Cart, pickup, dest, priority, dueInSeconds is { } due ? Now.AddSeconds(due) : null, Now, 0);

    private static DispatchPlanner Planner(PlannerRobot[] robots, PlannerMission[] pending) => new(new PlannerSettings(Now, "F2", 30, 0, 0.01m,
            new Dictionary<MissionPriority, decimal> { [MissionPriority.Normal] = 1, [MissionPriority.Urgent] = 4 },
            new Dictionary<Guid, string> { [Cart] = "Xe thuốc" }, new TripBattery(0.15, 15),
            new Dictionary<MissionPriority, int> { [MissionPriority.Normal] = 120, [MissionPriority.Urgent] = 30 }),
        robots, pending, (from, to) => Math.Abs(Corridor[from] - Corridor[to]));

    private static Dictionary<Guid, List<PlannerMission>> Assign(params (PlannerRobot Robot, PlannerMission[] Missions)[] trips) => trips.ToDictionary(trip => trip.Robot.Id, trip => trip.Missions.ToList());

    [Fact]
    public void First_come_first_served_fills_one_robot_after_the_other_in_the_order_of_the_queue()
    {
        PlannerRobot[] robots = [Robot("MED-01", 2), Robot("MED-02", 2)];
        PlannerMission[] pending = [Mission("NV-1", "C"), Mission("NV-2", "A"), Mission("NV-3", "A", "STORE"), Mission("NV-4", "C")];
        var first = Planner(robots, pending).FirstCome(robots);
        // NV-3 comes from the store: it cannot join the first robot (BR-10).
        Assert.Equal([["NV-1", "NV-2"], ["NV-3"]], first.Trips.Select(trip => trip.Missions.Select(mission => mission.Code).ToArray()));
        Assert.Equal([pending[3].Id], first.Waiting);
    }

    [Fact]
    public void The_comparison_counts_the_whole_queue_that_may_leave_now_on_both_sides()
    {
        var robot = Robot("MED-01", 1);
        PlannerMission[] pending = [Mission("NV-1", "C"), Mission("NV-2", "A", dueInSeconds: 100, priority: MissionPriority.Urgent),
            Mission("NV-3", "A", dueInSeconds: 7200) with { Earliest = Now.AddSeconds(6600) }];
        var planner = Planner([robot], pending);
        var chosen = planner.Evaluate(Assign((robot, [pending[1]])), fixedOrder: false);
        var compared = planner.Compare(chosen, [robot]);
        // Chosen: A after 30 m and 2 stops, home, then C. First come: C after 70 m and 2 stops, home, then A. The appointment in two hours counts for neither.
        double a = 30 + 60, c = 70 + 60;
        Assert.Equal((int)Math.Round((a + (a + 30 + c)) / 2), compared.AverageSec);
        Assert.Equal((int)Math.Round((c + (c + 70 + a)) / 2), compared.FirstComeAverageSec);
        Assert.Equal((0d, 0, 1), (compared.Late, compared.LateCount, compared.FirstComeLateCount));
        Assert.True(compared.FirstComeLate > 0);
    }

    [Fact]
    public void A_robot_that_is_back_later_starts_later_and_an_appointment_is_not_met_too_early()
    {
        var late = Robot("MED-01", 4) with { AvailableAt = Now.AddSeconds(100) };
        var appointment = Mission("NV-1", "A", dueInSeconds: 900) with { Earliest = Now.AddSeconds(300) };
        var planner = Planner([late], [appointment, Mission("NV-2", "C")]);
        Assert.Equal(["NV-2"], planner.FirstCome([late]).Trips.Single().Missions.Select(mission => mission.Code));
        var plan = planner.Evaluate(planner.Fallback([late]), fixedOrder: true);
        Assert.Equal((100, 110), ((plan.Trips.Single().StartAt - Now).TotalSeconds, (plan.Trips.Single().PickupAt - Now).TotalSeconds));
        Assert.False(planner.InTime(late, [appointment]));
        Assert.True(planner.InTime(late with { AvailableAt = Now.AddSeconds(210) }, [appointment]));
        // Alone it waits for the time of its appointment although the robot is home before that.
        var idle = planner.Evaluate(Assign((late, [])), fixedOrder: true).Deliveries[appointment.Id];
        Assert.Equal((appointment.Earliest!.Value, (Guid?)late.Id), (idle.Done, idle.ExpectedRobotId));
    }

    [Fact]
    public void What_the_operator_gave_to_a_robot_goes_with_that_robot()
    {
        PlannerRobot[] robots = [Robot("MED-01", 1), Robot("MED-02", 1)];
        var given = Mission("NV-2", "A") with { RobotId = robots[0].Id };
        var planner = Planner(robots, [Mission("NV-1", "A"), given]);
        Assert.Equal([("MED-01", "NV-2"), ("MED-02", "NV-1")], planner.Evaluate(planner.Fallback(robots), true).Trips
            .Select(trip => (robots.Single(robot => robot.Id == trip.RobotId).Code, trip.Missions.Single().Code)));
        Assert.False(DispatchPlanner.Fits(robots[1], [], given));
    }
}
