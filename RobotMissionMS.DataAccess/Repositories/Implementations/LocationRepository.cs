using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.DataAccess.Repositories.Implementations;

public sealed class LocationRepository(RobotMissionDbContext db) : ILocationRepository
{
    private static readonly MissionStatus[] Open = [MissionStatus.Pending, MissionStatus.Rescheduled, MissionStatus.Assigned, MissionStatus.InProgress];

    public async Task<IReadOnlyList<LocationRow>> GetLocationsAsync(string? floorCode, LocationKind? kind,
        CancellationToken cancellationToken = default)
    {
        var query = db.Locations.AsNoTracking().Where(location => location.Zone.IsActive);
        if (!string.IsNullOrWhiteSpace(floorCode))
            query = query.Where(location => location.Zone.Code == floorCode);
        if (kind.HasValue)
            query = query.Where(location => location.Kind == kind.Value);

        return await query.OrderBy(location => location.Zone.Code).ThenBy(location => location.SortOrder).ThenBy(location => location.Code)
            .Select(location => new LocationRow(location.Id, location.Code, location.Name, location.Description, location.ZoneId,
                location.Zone.Code, location.Zone.Name, location.Kind, location.MapNodeCode, location.IsRestrictedArea,
                location.RestrictedHours, location.IsActive, location.RectX, location.RectY, location.RectW, location.RectH,
                location.Kind == LocationKind.Charger || location.Kind == LocationKind.CleanStation
                    ? db.ChargingStations.Where(station => station.LocationId == location.Id).Select(station => (int?)station.Capacity).FirstOrDefault() : null,
                location.Kind == LocationKind.Charger || location.Kind == LocationKind.CleanStation
                    ? db.ChargingSessions.Count(session => session.ChargingStation.LocationId == location.Id && session.Status == ChargingSessionStatus.Charging) : null))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LocationManagementRow>> FindByCodeAsync(string code, CancellationToken cancellationToken = default) =>
        await db.Locations.AsNoTracking().Where(location => location.Code == code && location.IsActive && location.Zone.IsActive)
            .OrderBy(location => location.Zone.Code).Select(Management()).ToListAsync(cancellationToken);

    public Task<FloorLookupRow?> FindFloorAsync(string code, CancellationToken cancellationToken = default) => db.Zones.AsNoTracking()
        .Where(zone => zone.Code == code).Select(zone => new FloorLookupRow(zone.Id, zone.Code, zone.Name, zone.IsActive))
        .SingleOrDefaultAsync(cancellationToken);

    public Task<bool> NameTakenAsync(Guid floorId, string name, Guid? exceptLocationId, CancellationToken cancellationToken = default) =>
        db.Locations.AsNoTracking().AnyAsync(location => location.ZoneId == floorId && location.IsActive && location.Id != exceptLocationId
            && location.Name.ToLower() == name.ToLower(), cancellationToken);

    public Task<bool> PublishedMapContainsNodeAsync(Guid floorId, string nodeCode, CancellationToken cancellationToken = default) =>
        db.MapNodes.AsNoTracking().AnyAsync(node => node.Code == nodeCode
            && node.MapVersion.ZoneId == floorId && node.MapVersion.Status == MapVersionStatus.Published, cancellationToken);

    public Task<double?> PublishedMapHeightAsync(Guid floorId, CancellationToken cancellationToken = default) =>
        db.MapVersions.AsNoTracking().Where(version => version.ZoneId == floorId && version.Status == MapVersionStatus.Published)
            .Select(version => (double?)version.HeightM).SingleOrDefaultAsync(cancellationToken);

    public async Task<string?> FindFreeNodeAsync(Guid floorId, double x, double y, double radius, Guid? exceptLocationId,
        CancellationToken cancellationToken = default)
    {
        var used = db.Locations.Where(location => location.ZoneId == floorId && location.IsActive && location.Id != exceptLocationId)
            .Select(location => location.MapNodeCode);
        var nodes = await db.MapNodes.AsNoTracking().Where(node => node.MapVersion.ZoneId == floorId && node.MapVersion.Status == MapVersionStatus.Published
                && (node.NodeType == NodeType.Stop || node.NodeType == NodeType.Charger) && !used.Contains(node.Code))
            .Select(node => new { node.Code, node.CoordX, node.CoordY }).ToListAsync(cancellationToken);
        return nodes.Select(node => (node.Code, Distance: Math.Sqrt(Math.Pow(node.CoordX - x, 2) + Math.Pow(node.CoordY - y, 2))))
            .Where(node => node.Distance <= radius).OrderBy(node => node.Distance).Select(node => node.Code).FirstOrDefault();
    }

    public async Task<LocationManagementRow> CreateLocationAsync(LocationCreateRow row, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken)
            : null;
        var location = await db.Locations.SingleOrDefaultAsync(item => item.ZoneId == row.FloorId && item.Code == row.Code, cancellationToken);
        if (location is null)
        {
            location = new Location { Id = Guid.NewGuid(), ZoneId = row.FloorId, Code = row.Code };
            db.Locations.Add(location);
        }
        (location.Name, location.Description, location.Kind, location.MapNodeCode, location.IsRestrictedArea, location.RestrictedHours, location.IsActive) =
            (row.Name, row.Description, row.Kind, row.MapNodeCode, row.IsRestrictedArea, row.RestrictedHours, true);
        (location.RectX, location.RectY, location.RectW, location.RectH) = (null, null, null, null);
        await SetStationAsync(location, row.Ports, userId, occurredAtUtc, cancellationToken);
        AddAuditLog(userId, occurredAtUtc, "LOCATION_CREATED", $"Location:{row.Code};Node:{row.MapNodeCode}", row.FloorId);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return await db.Locations.AsNoTracking().Where(item => item.Id == location.Id).Select(Management()).SingleAsync(cancellationToken);
    }

    public async Task<LocationManagementRow> UpdateLocationAsync(Guid locationId, LocationUpdateRow change, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken)
            : null;
        var location = await db.Locations.SingleAsync(item => item.Id == locationId, cancellationToken);
        (location.Name, location.Description, location.Kind, location.MapNodeCode, location.IsRestrictedArea, location.RestrictedHours) =
            (change.Name, change.Description, change.Kind, change.MapNodeCode, change.IsRestrictedArea, change.RestrictedHours);
        await SetStationAsync(location, change.Ports, userId, occurredAtUtc, cancellationToken);
        AddAuditLog(userId, occurredAtUtc, "LOCATION_UPDATED", $"Location:{location.Code};Node:{location.MapNodeCode}", location.ZoneId);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return await db.Locations.AsNoTracking().Where(item => item.Id == locationId).Select(Management()).SingleAsync(cancellationToken);
    }

    /// <summary>
    /// A CHARGER or CLEAN_STATION keeps one station row with its ports; another kind puts its station out of service
    /// (charging history points to it).
    /// </summary>
    private async Task SetStationAsync(Location location, int? ports, Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken)
    {
        var station = await db.ChargingStations.SingleOrDefaultAsync(item => item.LocationId == location.Id, cancellationToken);
        var charging = location.Kind is LocationKind.Charger or LocationKind.CleanStation;
        if (!charging)
        {
            if (station is not null) station.Status = StationStatus.OutOfService;
            return;
        }
        if (station is null)
        {
            station = new ChargingStation { Id = Guid.NewGuid(), LocationId = location.Id, Name = location.Name, Capacity = ports ?? 1 };
            db.ChargingStations.Add(station);
            AddAuditLog(userId, occurredAtUtc, "CHARGING_STATION_CREATED", $"Location:{location.Code}", location.ZoneId);
        }
        station.StationType = location.Kind == LocationKind.CleanStation ? "CLEAN" : "STANDARD";
        station.Status = StationStatus.Operational;
        if (ports is { } value) station.Capacity = value;
    }

    public async Task<LocationManagementRow> UpdateLocationStatusAsync(Guid locationId, bool isActive, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken)
            : null;
        var location = await db.Locations.SingleAsync(item => item.Id == locationId, cancellationToken);
        location.IsActive = isActive;
        AddAuditLog(userId, occurredAtUtc, "LOCATION_STATUS_CHANGED", $"Location:{location.Code};Active:{isActive}", location.ZoneId);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return await db.Locations.AsNoTracking().Where(item => item.Id == locationId).Select(Management()).SingleAsync(cancellationToken);
    }

    /// <summary>locDelDo() of engine.js: the location stops being active (history points to it) and no mission type picks up there any more.</summary>
    public async Task DeleteLocationAsync(Guid locationId, Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken)
            : null;
        var location = await db.Locations.SingleAsync(item => item.Id == locationId, cancellationToken);
        location.IsActive = false;
        db.MissionTypePickupLocations.RemoveRange(await db.MissionTypePickupLocations.Where(pickup => pickup.LocationId == locationId).ToListAsync(cancellationToken));
        if (await db.ChargingStations.SingleOrDefaultAsync(station => station.LocationId == locationId, cancellationToken) is { } station)
            station.Status = StationStatus.OutOfService;
        AddAuditLog(userId, occurredAtUtc, "LOCATION_DELETED", $"Location:{location.Code}", location.ZoneId);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public async Task<LocationUsageRow> GetUsageAsync(Guid locationId, CancellationToken cancellationToken = default)
    {
        var pending = await db.Missions.AsNoTracking().Where(mission => (mission.FromLocationId == locationId || mission.ToLocationId == locationId)
            && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled))
            .OrderBy(mission => mission.MissionCode).Select(mission => mission.MissionCode).ToListAsync(cancellationToken);
        var schedules = await db.MissionScheduleStops.AsNoTracking().Where(stop => stop.LocationId == locationId && stop.Schedule.IsActive)
            .OrderBy(stop => stop.Schedule.Name).Select(stop => stop.Schedule.Name).Distinct().ToListAsync(cancellationToken);
        var activeSessions = await db.ChargingSessions.AsNoTracking().CountAsync(session => session.ChargingStation.LocationId == locationId
            && (session.Status == ChargingSessionStatus.Queued || session.Status == ChargingSessionStatus.Charging), cancellationToken);
        return new LocationUsageRow(pending, schedules, activeSessions);
    }

    public async Task<IReadOnlyDictionary<Guid, LocationUseRow>> GetUsesAsync(IReadOnlyCollection<Guid> floorIds, CancellationToken cancellationToken = default)
    {
        var locations = await db.Locations.AsNoTracking().Where(location => floorIds.Contains(location.ZoneId) && location.IsActive)
            .OrderBy(location => location.SortOrder).ThenBy(location => location.Code)
            .Select(location => new { location.Id, location.ZoneId, location.Kind }).ToListAsync(cancellationToken);
        var homes = await db.Robots.AsNoTracking().Where(robot => robot.DecommissionedAt == null && robot.HomeChargingStation != null
                && floorIds.Contains(robot.HomeChargingStation.Location.ZoneId))
            .OrderBy(robot => robot.RobotCode).Select(robot => new { robot.HomeChargingStation!.LocationId, robot.RobotCode }).ToListAsync(cancellationToken);
        var charging = await db.ChargingSessions.AsNoTracking().Where(session => session.Status == ChargingSessionStatus.Charging
                && floorIds.Contains(session.ChargingStation.Location.ZoneId))
            .OrderBy(session => session.Robot.RobotCode).Select(session => new { session.ChargingStation.LocationId, session.Robot.RobotCode }).ToListAsync(cancellationToken);
        var missions = await db.Missions.AsNoTracking().Where(mission => floorIds.Contains(mission.ZoneId) && Open.Contains(mission.Status))
            .Select(mission => new { mission.ZoneId, mission.MissionTypeId, mission.ToLocationId }).ToListAsync(cancellationToken);
        var trips = await db.TripStops.AsNoTracking().Where(stop => floorIds.Contains(stop.Trip.ZoneId)
                && (stop.Trip.Status == TripStatus.Dispatched || stop.Trip.Status == TripStatus.InProgress)
                && stop.Status != TripStopStatus.Done && stop.Status != TripStopStatus.Skipped)
            .Select(stop => new { stop.LocationId, stop.Trip.TripCode }).Distinct().ToListAsync(cancellationToken);
        var types = await db.MissionTypes.AsNoTracking().Where(type => type.Mode == MissionMode.Batch && type.PickupKind != null)
            .OrderBy(type => type.SortOrder).Select(type => new { type.Id, type.Name, type.PickupKind }).ToListAsync(cancellationToken);
        var chosen = await db.MissionTypePickupLocations.AsNoTracking().Where(pickup => floorIds.Contains(pickup.ZoneId) && pickup.Location.IsActive
                && pickup.Location.ZoneId == pickup.ZoneId)
            .Select(pickup => new { pickup.MissionTypeId, pickup.ZoneId, pickup.LocationId }).ToListAsync(cancellationToken);

        // pickupOf() of engine.js: the point chosen for the type on the floor, otherwise the first location of its pickup kind.
        var pickups = new Dictionary<Guid, List<(string Name, bool Busy)>>();
        foreach (var floorId in floorIds)
            foreach (var type in types)
            {
                var at = chosen.FirstOrDefault(pickup => pickup.MissionTypeId == type.Id && pickup.ZoneId == floorId)?.LocationId
                    ?? locations.FirstOrDefault(location => location.ZoneId == floorId && location.Kind == type.PickupKind)?.Id;
                if (at is not { } id) continue;
                var busy = missions.Any(mission => mission.ZoneId == floorId && mission.MissionTypeId == type.Id);
                (pickups.TryGetValue(id, out var list) ? list : pickups[id] = []).Add((type.Name, busy));
            }

        return locations.ToDictionary(location => location.Id, location => new LocationUseRow(
            homes.Where(home => home.LocationId == location.Id).Select(home => home.RobotCode).ToList(),
            charging.Where(session => session.LocationId == location.Id).Select(session => session.RobotCode).ToList(),
            missions.Count(mission => mission.ToLocationId == location.Id),
            trips.Where(trip => trip.LocationId == location.Id).Select(trip => trip.TripCode).Order(StringComparer.Ordinal).ToList(),
            pickups.GetValueOrDefault(location.Id) ?? []));
    }

    private static System.Linq.Expressions.Expression<Func<Location, LocationManagementRow>> Management() => location => new LocationManagementRow(
        location.Id, location.Code, location.Name, location.Description, location.ZoneId, location.Zone.Code, location.Zone.Name, location.Kind,
        location.MapNodeCode, location.IsRestrictedArea, location.RestrictedHours, location.IsActive, location.RectW != null,
        location.Kind == LocationKind.Charger || location.Kind == LocationKind.CleanStation
            ? location.ChargingStation == null ? null : (int?)location.ChargingStation.Capacity : null,
        location.Kind == LocationKind.Charger || location.Kind == LocationKind.CleanStation
            ? location.ChargingStation == null ? null : (int?)location.ChargingStation.ChargingSessions.Count(session => session.Status == ChargingSessionStatus.Charging) : null);

    private void AddAuditLog(Guid userId, DateTime occurredAtUtc, string action, string targetObject, Guid floorId) => db.ActivityLogs.Add(new ActivityLog
    {
        UserId = userId, Timestamp = DateTime.SpecifyKind(occurredAtUtc, DateTimeKind.Utc), Action = action, TargetObject = targetObject, ZoneId = floorId
    });
}
