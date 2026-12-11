using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Seeder;

/// <summary>Builds the route graph with the same rule as graphOf() in the frontend and publishes it.</summary>
internal static class MapSeeder
{
    internal sealed record Node(string Code, int PxX, int PxY, NodeType Type)
    {
        internal double X => PxX / 10.0;
        internal double Y => (440 - PxY) / 10.0;
    }

    /// <summary>
    /// Rooms, stations and waste points join the nearest corridor piece at a right angle through a junction "J:code"
    /// (a point inside a room joins that room); the points on each corridor piece are chained in order.
    /// Throws when an edge would cut through a room that neither end belongs to.
    /// </summary>
    internal static (IReadOnlyList<Node> Nodes, IReadOnlyList<(string From, string To)> Edges) BuildGraph(string floor)
    {
        var locations = ReferenceCatalog.Locations(floor);
        var byCode = locations.ToDictionary(x => x.Code);
        var rooms = locations.Where(x => x.RoomPxX is not null).ToArray();
        var pieces = ReferenceCatalog.Corridors(floor).Select(x => (A: byCode[x.From], B: byCode[x.To])).ToArray();
        foreach (var (a, b) in pieces)
            if (a.PxX != b.PxX && a.PxY != b.PxY) throw new InvalidOperationException($"{floor}: corridor {a.Code}-{b.Code} is not straight.");
        var nodes = locations.Select(x => new Node(x.Code, x.PxX, x.PxY,
            x.Kind == LocationKind.Corridor ? NodeType.Waypoint : x.IsStation ? NodeType.Charger : NodeType.Stop)).ToList();
        var edges = new List<(string From, string To)>();
        foreach (var location in locations.Where(x => x.Kind != LocationKind.Corridor))
        {
            var host = location.RoomPxX is null ? rooms.FirstOrDefault(r => Inside(r, location.PxX, location.PxY)) : null;
            if (host is not null) { edges.Add((location.Code, host.Code)); continue; }
            var foot = pieces.Select(x => Foot(x.A, x.B, location.PxX, location.PxY)).OfType<(int X, int Y)>()
                .Where(f => !CutsRoom(rooms, location.PxX, location.PxY, f.X, f.Y, location.Code))
                .OrderBy(f => Math.Abs(f.X - location.PxX) + Math.Abs(f.Y - location.PxY))
                .Select(f => ((int X, int Y)?)f).FirstOrDefault()
                ?? throw new InvalidOperationException($"{floor}: {location.Code} cannot reach a corridor without crossing a room.");
            var corner = nodes.FirstOrDefault(n => n.Type == NodeType.Waypoint && n.PxX == foot.X && n.PxY == foot.Y);
            if (corner is null) { corner = new Node("J:" + location.Code, foot.X, foot.Y, NodeType.Waypoint); nodes.Add(corner); }
            edges.Add((location.Code, corner.Code));
        }
        foreach (var (a, b) in pieces)
        {
            var onPiece = nodes.Where(n => n.Type == NodeType.Waypoint && Foot(a, b, n.PxX, n.PxY) == (n.PxX, n.PxY))
                .OrderBy(n => Math.Abs(n.PxX - a.PxX) + Math.Abs(n.PxY - a.PxY)).ToList();
            edges.AddRange(onPiece.Zip(onPiece.Skip(1), (x, y) => (x.Code, y.Code)));
        }
        var at = nodes.ToDictionary(x => x.Code);
        foreach (var (from, to) in edges)
            if (CutsRoom(rooms, at[from].PxX, at[from].PxY, at[to].PxX, at[to].PxY, from, to))
                throw new InvalidOperationException($"{floor}: edge {from}-{to} cuts through a room.");
        return (nodes, edges);
    }

    /// <summary>The point of a straight corridor piece at a right angle from (x, y), or null when (x, y) is beside neither end.</summary>
    private static (int X, int Y)? Foot(ReferenceCatalog.LocationSpec a, ReferenceCatalog.LocationSpec b, int x, int y)
    {
        if (a.PxY == b.PxY) return x >= Math.Min(a.PxX, b.PxX) && x <= Math.Max(a.PxX, b.PxX) ? (x, a.PxY) : null;
        return y >= Math.Min(a.PxY, b.PxY) && y <= Math.Max(a.PxY, b.PxY) ? (a.PxX, y) : null;
    }

    private static bool Inside(ReferenceCatalog.LocationSpec room, int x, int y)
        => x >= room.RoomPxX && x <= room.RoomPxX + room.RoomPxW && y >= room.RoomPxY && y <= room.RoomPxY + room.RoomPxH;

    /// <summary>True when the line passes through the inside of a room that does not hold either end (the rooms named in own are allowed).</summary>
    private static bool CutsRoom(IEnumerable<ReferenceCatalog.LocationSpec> rooms, int x1, int y1, int x2, int y2, params string[] own)
    {
        var steps = Math.Max(Math.Abs(x2 - x1), Math.Abs(y2 - y1));
        foreach (var room in rooms)
        {
            if (own.Contains(room.Code) || Inside(room, x1, y1) || Inside(room, x2, y2)) continue;
            for (var i = 1; i < steps; i++)
            {
                double x = x1 + (x2 - x1) * (double)i / steps, y = y1 + (y2 - y1) * (double)i / steps;
                if (x > room.RoomPxX && x < room.RoomPxX + room.RoomPxW && y > room.RoomPxY && y < room.RoomPxY + room.RoomPxH) return true;
            }
        }
        return false;
    }

    /// <summary>Returns true when a new version was published.</summary>
    internal static async Task<bool> EnsurePublishedAsync(RobotMissionDbContext db, Zone zone)
    {
        var maps = await db.MapVersions.Where(x => x.ZoneId == zone.Id).ToListAsync();
        var published = maps.SingleOrDefault(x => x.Status == MapVersionStatus.Published);
        var marker = published is null ? null : SeedMarker(published);
        if (marker == ReferenceCatalog.Marker) return false;
        if (published is not null && !ReferenceCatalog.OlderMarkers.Contains(marker))
            throw new InvalidOperationException($"{zone.Code} has a published map that is not a seed map. Nothing was changed; transaction rolled back.");
        if (published is null && maps.Count > 0)
            throw new InvalidOperationException($"{zone.Code} has maps but none is published. Nothing was changed; transaction rolled back.");
        if (published is not null)
        {
            // Saved first: only one PUBLISHED version per floor is allowed.
            published.Status = MapVersionStatus.Archived;
            await db.SaveChangesAsync();
        }

        var (specs, links) = BuildGraph(zone.Code);
        var nodes = specs.ToDictionary(x => x.Code, x => new MapNode { Id = Guid.NewGuid(), Code = x.Code, CoordX = x.X, CoordY = x.Y, NodeType = x.Type });
        var edges = links.Select(x => new MapEdge { Id = Guid.NewGuid(), FromNodeId = nodes[x.From].Id, ToNodeId = nodes[x.To].Id,
            DistanceMeters = Distance(nodes[x.From], nodes[x.To]), IsBidirectional = true }).ToList();
        db.MapVersions.Add(new MapVersion
        {
            Id = Guid.NewGuid(), ZoneId = zone.Id, VersionNo = maps.Select(x => x.VersionNo).DefaultIfEmpty(0).Max() + 1,
            WidthM = ReferenceCatalog.MapWidthM, HeightM = ReferenceCatalog.MapHeightM, CorridorY = ReferenceCatalog.CorridorYM,
            Status = MapVersionStatus.Published, ImportedAt = DateTime.UtcNow, PublishedAt = DateTime.UtcNow,
            MapNodes = nodes.Values.ToList(), MapEdges = edges,
            SourceJson = JsonSerializer.Serialize(new { seed = ReferenceCatalog.Marker, widthM = ReferenceCatalog.MapWidthM,
                heightM = ReferenceCatalog.MapHeightM, corridorY = ReferenceCatalog.CorridorYM,
                nodes = nodes.Values.Select(x => new { code = x.Code, x = x.CoordX, y = x.CoordY }),
                edges = links.Select(x => new { from = x.From, to = x.To, distanceMeters = Distance(nodes[x.From], nodes[x.To]), bidirectional = true }) })
        });
        await db.SaveChangesAsync();
        return true;
    }

    private static double Distance(MapNode a, MapNode b) => Math.Round(Math.Sqrt(Math.Pow(a.CoordX - b.CoordX, 2) + Math.Pow(a.CoordY - b.CoordY, 2)), 3);

    private static string? SeedMarker(MapVersion map)
    {
        using var source = JsonDocument.Parse(map.SourceJson);
        return source.RootElement.ValueKind == JsonValueKind.Object && source.RootElement.TryGetProperty("seed", out var value) ? value.GetString() : null;
    }

    internal static async Task ExportMapJsonAsync(string floor, string outputPath)
    {
        var (specs, links) = BuildGraph(floor);
        var locations = ReferenceCatalog.Locations(floor);
        var nodes = specs.Select(x => new
        {
            id = x.Code,
            x = x.X,
            y = x.Y,
            type = x.Type.ToString().ToLowerInvariant()
        }).ToList();
        var edges = links.Select(x => new
        {
            from = x.From,
            to = x.To
        }).ToList();
        var rooms = locations.Where(x => x.RoomPxX is not null).Select(x => new
        {
            id = x.Code,
            name = x.Name,
            x = x.RectX,
            y = x.RectY,
            width = x.RectW,
            height = x.RectH
        }).ToList();
        var output = new
        {
            floor,
            widthM = ReferenceCatalog.MapWidthM,
            heightM = ReferenceCatalog.MapHeightM,
            corridorY = ReferenceCatalog.CorridorYM,
            nodes,
            edges,
            rooms
        };
        var json = JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(outputPath, json);
    }
}
