using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Plans.DTOs;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Turns the planning context of one floor into a request for the AI scheduler and its answer back into an assignment.</summary>
public static class AiPlanning
{
    public static AiPlanRequest Request(PlanningContext context)
    {
        var settings = context.Settings;
        var tasks = context.Pending.Where(mission => mission.Pickup is not null && context.Routes.Reachable(mission.Pickup, mission.Dest))
            .Select(mission => new AiPlanTask(mission.Code, DatabaseNames.Of(mission.Priority), Type(context, mission.RobotTypeId), mission.Pickup!, mission.Dest, 1, settings.Due(mission),
                mission.Earliest, context.Robots.FirstOrDefault(robot => robot.Id == mission.RobotId)?.Code))
            .ToList();
        // Robots that may leave and robots that are back soon get a trip; the others only say when they are free.
        // A robot without compartments never fits a mission; the AI counts at least one, so it is not offered.
        var next = context.Next.Where(robot => robot.Home is not null && robot.Slots > 0).ToList();
        var nextIds = next.Select(robot => robot.Id).ToHashSet();
        var ready = context.Ready.Select(robot => robot.Id).ToHashSet();
        var busy = context.Robots.Where(robot => !nextIds.Contains(robot.Id) && robot.AvailableAt is not null && robot.Home is not null).ToList();
        var nodes = next.Concat(busy).Select(robot => robot.Home!).Concat(tasks.Select(task => task.Pickup)).Concat(tasks.Select(task => task.Dropoff))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        var distances = new Dictionary<string, Dictionary<string, double>>();
        for (var i = 0; i < nodes.Count; i++)
            // contracts/ai-api.md: a pair left out has no way (a locked edge, D3).
            distances[nodes[i]] = nodes.Skip(i + 1).Where(node => context.Routes.Reachable(nodes[i], node) && context.Routes.Reachable(node, nodes[i]))
                .ToDictionary(node => node, node => Math.Round(context.Routes.Distance(nodes[i], node), 2));

        var weights = settings.Weights.ToDictionary(pair => DatabaseNames.Of(pair.Key), pair => (double)pair.Value);
        var config = new AiPlanConfig(weights, settings.GraceSeconds, (double)settings.Beta, settings.StopSeconds, context.MinBattery)
            { BatteryPerMeter = settings.Battery.PercentPerMeter, ReserveBattery = settings.Battery.ReservePercent };
        return new AiPlanRequest(settings.Now, config,
            next.Select(robot => Robot(context, robot, ready.Contains(robot.Id) ? null : robot.AvailableAt)).ToList(),
            busy.Select(robot => Robot(context, robot, robot.AvailableAt)).ToList(),
            tasks, distances);
    }

    /// <summary>
    /// The trips of the answer as robot → missions in delivery order, with every robot that may get a trip present (the order of the trips).
    /// Null when the answer breaks a rule (unknown or busy robot, a mission twice, BR-10/11/13, a battery too low for the trip, an appointment
    /// met too early, not the robot the Operator chose): the fallback plans instead.
    /// </summary>
    public static Dictionary<Guid, List<PlannerMission>>? Assign(PlanningContext context, AiPlanReply reply)
    {
        var robots = context.Next.ToDictionary(robot => robot.Code, StringComparer.Ordinal);
        var missions = context.Pending.ToDictionary(mission => mission.Code, StringComparer.Ordinal);
        var assign = context.Next.ToDictionary(robot => robot.Id, _ => new List<PlannerMission>());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var trips = new HashSet<string>(StringComparer.Ordinal);
        var planner = context.Planner();
        foreach (var trip in reply.Plans ?? [])
        {
            if (!robots.TryGetValue(trip.RobotId, out var robot) || !trips.Add(trip.RobotId)) return null;
            var picked = trip.Stops.Where(stop => stop.Action == "PICKUP").SelectMany(stop => stop.TaskIds).ToHashSet(StringComparer.Ordinal);
            foreach (var code in trip.Stops.Where(stop => stop.Action == "DELIVER").SelectMany(stop => stop.TaskIds))
            {
                if (!picked.Contains(code) || !seen.Add(code) || !missions.TryGetValue(code, out var mission) || !DispatchPlanner.Fits(robot, assign[robot.Id], mission)
                    || !planner.CanReach(robot, mission)) return null;
                assign[robot.Id].Add(mission);
            }
            if (picked.Count != assign[robot.Id].Count) return null;
            if (picked.Count > 0 && robot.Battery < planner.BatteryNeeded(robot, assign[robot.Id])) return null;
            if (!planner.InTime(robot, assign[robot.Id])) return null;
        }
        return assign;
    }

    private static AiPlanRobot Robot(PlanningContext context, PlannerRobot robot, DateTime? availableAt) =>
        new(robot.Code, Type(context, robot.TypeId), robot.Home!, robot.SpeedMs > 0 ? robot.SpeedMs : 1, robot.Slots, robot.Battery, availableAt);

    private static string Type(PlanningContext context, Guid typeId) => context.TypeCodes.GetValueOrDefault(typeId, typeId.ToString("D"));
}
