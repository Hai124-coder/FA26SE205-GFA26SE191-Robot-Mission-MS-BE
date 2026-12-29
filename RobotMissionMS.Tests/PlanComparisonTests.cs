using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>What a plan is compared with: the same missions, sent one after the other in the order they were created.</summary>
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
            new Dictionary<MissionPriority, decimal> { [MissionPriority.Normal] = 1, [MissionPriority.High] = 2, [MissionPriority.Urgent] = 4 },
            new Dictionary<Guid, string> { [Cart] = "Xe thuốc" }, new TripBattery(0.15, 15),
            new Dictionary<MissionPriority, int> { [MissionPriority.Normal] = 120, [MissionPriority.High] = 60, [MissionPriority.Urgent] = 30 }),
        robots, pending, (from, to) => Math.Abs(Corridor[from] - Corridor[to]));

    [Fact]
    public void A_mission_the_plan_leaves_waiting_does_not_make_the_simple_way_longer()
    {
        var robot = Robot("MED-01", 4);
        PlannerMission[] pending = [Mission("NV-1", "A"), Mission("NV-2", "B"), Mission("NV-3", "C")];
        var planner = Planner([robot], pending);
        var plan = planner.Evaluate(new Dictionary<Guid, List<PlannerMission>> { [robot.Id] = [pending[0], pending[1]] }, fixedOrder: false);
        Assert.Equal([pending[2].Id], plan.Waiting);

        var simple = planner.Baseline([robot], plan);
        Assert.Equal(["NV-1", "NV-2"], simple.Trips.Single().Missions.Select(mission => mission.Code));
        Assert.Equal((100, plan.DistanceM, plan.Finish), (simple.DistanceM, simple.DistanceM, simple.Finish)); // home → pharmacy → A → B → home
        Assert.Equal(plan.Late, simple.Late);
    }

    [Fact]
    public void Two_robots_side_by_side_finish_before_one_robot_that_does_everything()
    {
        PlannerRobot[] robots = [Robot("MED-01", 4), Robot("MED-02", 4)];
        PlannerMission[] pending = [Mission("NV-1", "A"), Mission("NV-2", "C"), Mission("NV-3", "A"), Mission("NV-4", "C", dueInSeconds: 140, priority: MissionPriority.Urgent)];
        var planner = Planner(robots, pending);
        var plan = planner.Evaluate(new Dictionary<Guid, List<PlannerMission>> { [robots[0].Id] = [pending[1], pending[3]], [robots[1].Id] = [pending[0], pending[2]] }, fixedOrder: false);
        var simple = planner.Baseline(robots, plan);

        Assert.Equal("MED-01", robots.Single(robot => robot.Id == simple.Trips.Single().RobotId).Code);
        // One robot goes to A, C, A and C again: 10 + 20 + 40 + 40 + 40 + 70 m and 5 stops. Two robots need 140 + 60 m, the longer one with 2 stops.
        Assert.Equal((220, 200), (simple.DistanceM, plan.DistanceM));
        Assert.Equal((220 + 5 * 30, 140 + 2 * 30), ((simple.Finish - Now).TotalSeconds, (plan.Finish - Now).TotalSeconds));
        Assert.Equal(0, plan.Late);
        Assert.True(simple.Late > 0);
    }

    [Fact]
    public void What_finds_no_robot_in_the_first_round_of_the_simple_way_still_counts()
    {
        PlannerRobot[] robots = [Robot("MED-01", 1), Robot("MED-02", 2)];
        PlannerMission[] pending = [Mission("NV-1", "A"), Mission("NV-2", "A"), Mission("NV-3", "B", "STORE")];
        var planner = Planner(robots, pending);
        var plan = planner.Evaluate(new Dictionary<Guid, List<PlannerMission>> { [robots[0].Id] = [pending[2]], [robots[1].Id] = [pending[0], pending[1]] }, fixedOrder: false);
        var simple = planner.Baseline(robots, plan);

        // NV-1 fills MED-01, NV-2 takes MED-02, so NV-3 from the store goes after one of them is back: 60 m and 2 stops, then 100 m and 2 stops.
        Assert.Equal((2, 60 + 60 + 100), (simple.Trips.Count, simple.DistanceM));
        Assert.Equal((60 + 60 + 100 + 60, 100 + 60), ((simple.Finish - Now).TotalSeconds, (plan.Finish - Now).TotalSeconds));
    }
}
