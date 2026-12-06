using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.DataAccess.Repositories.Implementations;

public sealed class FloorRepository(RobotMissionDbContext db) : IFloorRepository
{
    public async Task<IReadOnlyList<FloorRow>> GetFloorsAsync(CancellationToken cancellationToken = default) =>
        await db.Zones.AsNoTracking().OrderBy(zone => zone.Code)
            .Select(zone => new FloorRow(zone.Id, zone.Code, zone.Name, zone.Description, zone.IsActive, zone.OperationMode))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, FloorUsageRow>> GetUsageAsync(CancellationToken cancellationToken = default) =>
        await db.Zones.AsNoTracking().Select(zone => new
        {
            zone.Id,
            Usage = new FloorUsageRow(
                db.MapVersions.Any(map => map.ZoneId == zone.Id && map.Status == MapVersionStatus.Published && map.BackgroundImagePath != null && map.BackgroundImagePath != ""),
                db.Locations.Count(location => location.ZoneId == zone.Id && location.IsActive),
                db.Robots.Count(robot => robot.ZoneId == zone.Id && robot.DecommissionedAt == null),
                db.Missions.Count(mission => mission.ZoneId == zone.Id && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled
                    || mission.Status == MissionStatus.Assigned || mission.Status == MissionStatus.InProgress)),
                db.MissionSchedules.Count(schedule => schedule.ZoneId == zone.Id && schedule.DeletedAt == null),
                db.Trips.Count(trip => trip.ZoneId == zone.Id && (trip.Status == TripStatus.Dispatched || trip.Status == TripStatus.InProgress)))
        }).ToDictionaryAsync(row => row.Id, row => row.Usage, cancellationToken);

    public Task<FloorRow?> FindFloorByCodeAsync(string floorCode, CancellationToken cancellationToken = default) =>
        db.Zones.AsNoTracking().Where(zone => zone.Code == floorCode)
            .Select(zone => new FloorRow(zone.Id, zone.Code, zone.Name, zone.Description, zone.IsActive, zone.OperationMode))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<bool> NameTakenAsync(string name, Guid? exceptZoneId, CancellationToken cancellationToken = default) =>
        db.Zones.AsNoTracking().AnyAsync(zone => zone.IsActive && zone.Id != exceptZoneId && zone.Name.ToLower() == name.ToLower(), cancellationToken);

    public async Task<PublishedMapRow?> GetPublishedMapAsync(Guid zoneId, CancellationToken cancellationToken = default)
    {
        var map = await db.MapVersions.AsNoTracking()
            .Where(version => version.ZoneId == zoneId && version.Status == MapVersionStatus.Published)
            .Select(version => new { version.Id, version.VersionNo, version.BackgroundImagePath, version.WidthM, version.HeightM, version.CorridorY })
            .SingleOrDefaultAsync(cancellationToken);
        if (map is null)
            return null;

        var nodes = await db.MapNodes.AsNoTracking().Where(node => node.MapVersionId == map.Id).OrderBy(node => node.Code)
            .Select(node => new MapNodeRow(node.Id, node.Code, node.NodeType, node.CoordX, node.CoordY))
            .ToListAsync(cancellationToken);
        var edges = await db.MapEdges.AsNoTracking().Where(edge => edge.MapVersionId == map.Id).OrderBy(edge => edge.FromNode.Code).ThenBy(edge => edge.ToNode.Code)
            .Select(edge => new MapEdgeRow(edge.Id, edge.FromNode.Code, edge.ToNode.Code, edge.DistanceMeters, edge.IsBidirectional, edge.IsBlocked, edge.BlockReason))
            .ToListAsync(cancellationToken);

        return new PublishedMapRow(map.Id, map.VersionNo, map.BackgroundImagePath, map.WidthM, map.HeightM, map.CorridorY, nodes, edges);
    }

    public Task<bool> HasPublishedMapAsync(Guid zoneId, CancellationToken cancellationToken = default) =>
        db.MapVersions.AsNoTracking().AnyAsync(version => version.ZoneId == zoneId
            && version.Status == MapVersionStatus.Published, cancellationToken);

    public async Task<(FloorRow Floor, int CopiedLocations)> CreateFloorAsync(string code, string name, string? description, FloorRow? copyFrom,
        Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var at = DateTime.SpecifyKind(occurredAtUtc, DateTimeKind.Utc);
        var zone = new Zone { Id = Guid.NewGuid(), Code = code, Name = name, Description = description, IsActive = true,
            OperationMode = ZoneMode.Normal };
        db.Zones.Add(zone);
        var copied = copyFrom is null ? 0 : await CopyLayoutAsync(copyFrom, zone, userId, at, cancellationToken);
        AddAuditLog(userId, at, "FLOOR_CREATED", copyFrom is null ? $"Floor:{code}" : $"Floor:{code};CopyFrom:{copyFrom.Code};Locations:{copied}");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (new FloorRow(zone.Id, zone.Code, zone.Name, zone.Description, zone.IsActive, zone.OperationMode), copied);
    }

    // saveFloor() of engine.js: codes under the old floor prefix take the new prefix, the others get it in front.
    private async Task<int> CopyLayoutAsync(FloorRow source, Zone zone, Guid userId, DateTime at, CancellationToken cancellationToken)
    {
        string Rename(string value) => value.StartsWith("J:", StringComparison.Ordinal) ? "J:" + Rename(value[2..])
            : value.StartsWith(source.Code + "-", StringComparison.Ordinal) ? zone.Code + value[source.Code.Length..] : zone.Code + "-" + value;

        var map = await db.MapVersions.AsNoTracking().Include(version => version.MapNodes).Include(version => version.MapEdges)
            .SingleOrDefaultAsync(version => version.ZoneId == source.Id && version.Status == MapVersionStatus.Published, cancellationToken);
        if (map is not null)
        {
            var copy = new MapVersion { Id = Guid.NewGuid(), ZoneId = zone.Id, VersionNo = 1, BackgroundImagePath = map.BackgroundImagePath,
                WidthM = map.WidthM, HeightM = map.HeightM, CorridorY = map.CorridorY, Status = MapVersionStatus.Published,
                ImportedByUserId = userId, ImportedAt = at, PublishedByUserId = userId, PublishedAt = at, SourceJson = "{}" };
            var nodes = map.MapNodes.ToDictionary(node => node.Id, node => new MapNode { Id = Guid.NewGuid(), MapVersionId = copy.Id,
                Code = Rename(node.Code), NodeType = node.NodeType, CoordX = node.CoordX, CoordY = node.CoordY });
            var edges = map.MapEdges.Select(edge => new MapEdge { Id = Guid.NewGuid(), MapVersionId = copy.Id, FromNodeId = nodes[edge.FromNodeId].Id,
                ToNodeId = nodes[edge.ToNodeId].Id, DistanceMeters = edge.DistanceMeters, IsBidirectional = edge.IsBidirectional }).ToList();
            copy.SourceJson = JsonSerializer.Serialize(new
            {
                widthM = copy.WidthM, heightM = copy.HeightM, corridorY = copy.CorridorY,
                nodes = nodes.Values.Select(node => new { code = node.Code, nodeType = NodeTypeName(node.NodeType), x = node.CoordX, y = node.CoordY }),
                edges = edges.Select(edge => new { from = nodes.Values.Single(node => node.Id == edge.FromNodeId).Code,
                    to = nodes.Values.Single(node => node.Id == edge.ToNodeId).Code, distanceMeters = edge.DistanceMeters, isBidirectional = edge.IsBidirectional })
            });
            db.MapVersions.Add(copy); db.MapNodes.AddRange(nodes.Values); db.MapEdges.AddRange(edges);
        }

        var locations = await db.Locations.AsNoTracking().Where(location => location.ZoneId == source.Id && location.IsActive)
            .OrderBy(location => location.SortOrder).ThenBy(location => location.Code).ToListAsync(cancellationToken);
        var stations = await db.ChargingStations.AsNoTracking().Where(station => station.Location.ZoneId == source.Id)
            .ToDictionaryAsync(station => station.LocationId, cancellationToken);
        foreach (var location in locations)
        {
            var copy = new Location { Id = Guid.NewGuid(), ZoneId = zone.Id, Code = Rename(location.Code), Name = location.Name, Description = location.Description,
                Kind = location.Kind, MapNodeCode = Rename(location.MapNodeCode), IsRestrictedArea = location.IsRestrictedArea, RestrictedHours = location.RestrictedHours,
                IsActive = true, RectX = location.RectX, RectY = location.RectY, RectW = location.RectW, RectH = location.RectH, SortOrder = location.SortOrder };
            db.Locations.Add(copy);
            if (stations.TryGetValue(location.Id, out var station))
                db.ChargingStations.Add(new ChargingStation { Id = Guid.NewGuid(), LocationId = copy.Id, Name = station.Name, StationType = station.StationType,
                    Capacity = station.Capacity, Status = StationStatus.Operational });
        }
        return locations.Count;
    }

    public async Task<(FloorRow Floor, bool Changed)> UpdateFloorAsync(Guid zoneId, string name, string? description, string? background,
        Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var zone = await db.Zones.SingleAsync(item => item.Id == zoneId, cancellationToken);
        var changes = new List<string>();
        if (zone.Name != name) changes.Add("name");
        if ((zone.Description ?? string.Empty) != (description ?? string.Empty)) changes.Add("description");
        zone.Name = name;
        zone.Description = description;
        if (background is not null)
        {
            var map = await db.MapVersions.SingleAsync(version => version.ZoneId == zoneId
                && version.Status == MapVersionStatus.Published, cancellationToken);
            var value = background.Length == 0 ? null : background;
            if (map.BackgroundImagePath != value) changes.Add(value is null ? "background removed" : "background");
            map.BackgroundImagePath = value;
        }

        if (changes.Count > 0)
        {
            AddAuditLog(userId, occurredAtUtc, "FLOOR_UPDATED", $"Floor:{zone.Code};{string.Join(",", changes)}");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return (new FloorRow(zone.Id, zone.Code, zone.Name, zone.Description, zone.IsActive, zone.OperationMode), changes.Count > 0);
    }

    public async Task<FloorDeleteData> DeleteFloorAsync(Guid zoneId, Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var zone = await db.Zones.FromSqlInterpolated($"SELECT * FROM public.\"Zones\" WHERE \"Id\" = {zoneId} FOR UPDATE").SingleAsync(cancellationToken);
        var onlyFloor = !await db.Zones.AnyAsync(other => other.IsActive && other.Id != zoneId, cancellationToken);
        var robots = await db.Robots.CountAsync(robot => robot.ZoneId == zoneId && robot.DecommissionedAt == null, cancellationToken);
        var open = await db.Missions.CountAsync(mission => mission.ZoneId == zoneId && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled
            || mission.Status == MissionStatus.Assigned || mission.Status == MissionStatus.InProgress), cancellationToken);
        if (onlyFloor || robots > 0 || open > 0) return new FloorDeleteData(false, onlyFloor, robots, open);

        var at = DateTime.SpecifyKind(occurredAtUtc, DateTimeKind.Utc);
        var locations = await db.Locations.Where(location => location.ZoneId == zoneId && location.IsActive).ToListAsync(cancellationToken);
        foreach (var location in locations) location.IsActive = false;
        var schedules = await db.MissionSchedules.Where(schedule => schedule.ZoneId == zoneId && schedule.DeletedAt == null).ToListAsync(cancellationToken);
        foreach (var schedule in schedules) (schedule.IsActive, schedule.DeletedAt) = (false, at);
        zone.IsActive = false;
        AddAuditLog(userId, at, "FLOOR_DELETED", $"Floor:{zone.Code};Locations:{locations.Count};Schedules:{schedules.Count}");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new FloorDeleteData(true, false, 0, 0);
    }

    private static string NodeTypeName(NodeType type) => type switch
    {
        NodeType.Waypoint => "WAYPOINT", NodeType.Stop => "STOP", NodeType.Charger => "CHARGER", _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private void AddAuditLog(Guid userId, DateTime occurredAtUtc, string action, string targetObject) => db.ActivityLogs.Add(new ActivityLog
    {
        UserId = userId, Timestamp = DateTime.SpecifyKind(occurredAtUtc, DateTimeKind.Utc), Action = action, TargetObject = targetObject
    });
}
