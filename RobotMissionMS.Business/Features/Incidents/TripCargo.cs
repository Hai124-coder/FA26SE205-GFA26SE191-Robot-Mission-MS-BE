using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Incidents;

/// <summary>
/// cargoOf() of engine.js: what is left of a trip and where its cargo is, from what the robot reported. Onboard = on the robot, pickup = still
/// at the pickup, route = scheduled route, none = nothing to deliver. The trip comes with its stops, their locations and its missions.
/// </summary>
internal sealed record TripCargo(IncidentCargoState State, List<Mission> Remaining, List<TripStop> Left, Location? Pickup)
{
    public static TripCargo Of(Trip? trip)
    {
        if (trip is null) return new TripCargo(IncidentCargoState.None, [], [], null);
        var stops = trip.TripStops.OrderBy(stop => stop.Seq).ToList();
        if (trip.Kind is TripKind.Waste or TripKind.Clean)
        {
            var left = stops.Where(IsOpen).ToList();
            return left.Count > 0 ? new TripCargo(IncidentCargoState.Route, trip.Missions.ToList(), left, null) : new TripCargo(IncidentCargoState.None, [], [], null);
        }
        var pickup = stops.FirstOrDefault(stop => stop.Action == TripStopAction.Pickup);
        var remaining = stops.Where(stop => stop.Action == TripStopAction.Drop && IsOpen(stop))
            .SelectMany(stop => trip.Missions.Where(mission => mission.ToLocationId == stop.LocationId && mission.TripId == trip.Id && IsOpen(mission)).OrderBy(mission => mission.SlotNo))
            .Distinct().ToList();
        var state = remaining.Count == 0 ? IncidentCargoState.None
            : pickup?.Status == TripStopStatus.Done || remaining.Any(mission => mission.OnboardSince is not null) ? IncidentCargoState.Onboard : IncidentCargoState.Pickup;
        return new TripCargo(state, remaining, [], pickup?.Location);
    }

    public static bool IsOpen(TripStop stop) => stop.Status is not (TripStopStatus.Done or TripStopStatus.Skipped);
    public static bool IsOpen(Mission mission) => mission.Status is MissionStatus.Assigned or MissionStatus.InProgress;

    /// <summary>
    /// A robot without a connection goes on with its order (contracts/mqtt.md 1c), and unsure means its messages got lost: then only someone who
    /// looks into the robot knows where the cargo is.
    /// </summary>
    public bool MustBeAsked(Robot robot, bool unsure) => (unsure || !robot.IsConnected) && State is IncidentCargoState.Pickup or IncidentCargoState.Onboard;
}
