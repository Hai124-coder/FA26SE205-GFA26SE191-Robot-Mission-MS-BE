using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Incidents;

internal static class IncidentQueries
{
    private const string MinBatteryKey = "Battery.MinDispatchPercent";
    private const string HeartbeatKey = "Robot.HeartbeatTimeoutSeconds";

    /// <summary>spare() of engine.js: same type, same floor, free, connected, enough battery for what is left of the trip (BR-12); the fullest
    /// battery first.</summary>
    public static async Task<Robot?> SpareRobotAsync(this RobotMissionDbContext db, Robot robot, Trip? trip, CancellationToken ct)
    {
        var minimum = await db.MinDispatchBatteryAsync(ct);
        var candidates = await db.Robots.Where(value => value.Id != robot.Id && value.RobotTypeId == robot.RobotTypeId && value.ZoneId == robot.ZoneId
                && value.State == RobotState.Available && value.IsConnected && !value.AwaitingFirstConnection && value.SuspendRequestedAt == null
                && value.DecommissionedAt == null && value.Battery >= minimum)
            .OrderByDescending(value => value.Battery).ThenBy(value => value.RobotCode).ToListAsync(ct);
        foreach (var candidate in candidates)
            if (!await db.HasRobotWorkAsync(candidate.Id, ct) && await db.LastsForRestAsync(candidate, trip, ct)) return candidate;
        return null;
    }

    /// <summary>The replacement robot drives from its home through the stops still open and back. The trip comes with its stops and their locations.</summary>
    public static async Task<bool> LastsForRestAsync(this RobotMissionDbContext db, Robot robot, Trip? trip, CancellationToken ct)
    {
        if (trip is null) return true;
        var home = await db.ChargingStations.AsNoTracking().Where(value => value.Id == robot.HomeChargingStationId).Select(value => value.Location.MapNodeCode).SingleOrDefaultAsync(ct);
        var open = trip.TripStops.Where(stop => stop.Status is not (TripStopStatus.Done or TripStopStatus.Skipped)).OrderBy(stop => stop.Seq).Select(stop => stop.Location.MapNodeCode);
        var distance = (await MapRoutes.LoadAsync(db, trip.MapVersionId, ct)).Length([home, .. open, home]);
        return (await TripBattery.LoadAsync(db, ct)).Lasts(robot.Battery, distance);
    }

    /// <summary>Trips with all that TripCargo looks at.</summary>
    public static IQueryable<Trip> TripsWithCargo(this RobotMissionDbContext db) => db.Trips.Include(trip => trip.TripStops).ThenInclude(stop => stop.Location)
        .Include(trip => trip.Missions).ThenInclude(mission => mission.ToLocation).AsSplitQuery();

    public static Task<Trip?> OpenOfAsync(this IQueryable<Trip> trips, Guid robotId, CancellationToken ct) => trips
        .Where(trip => trip.RobotId == robotId && (trip.Status == TripStatus.Dispatched || trip.Status == TripStatus.InProgress))
        .OrderByDescending(trip => trip.CreatedAt).FirstOrDefaultAsync(ct);

    public static Task<int> MinDispatchBatteryAsync(this RobotMissionDbContext db, CancellationToken ct) => db.SettingAsync(MinBatteryKey, 20, ct);
    public static Task<int> HeartbeatTimeoutAsync(this RobotMissionDbContext db, CancellationToken ct) => db.SettingAsync(HeartbeatKey, 5, ct);

    private static async Task<int> SettingAsync(this RobotMissionDbContext db, string key, int fallback, CancellationToken ct)
    {
        var text = await db.SystemSettings.AsNoTracking().Where(setting => setting.Key == key).Select(setting => setting.Value).SingleOrDefaultAsync(ct);
        return int.TryParse(text, out var value) ? value : fallback;
    }
}
