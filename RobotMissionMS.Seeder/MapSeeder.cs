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

    internal static (IReadOnlyList<Node> Nodes, IReadOnlyList<(string From, string To)> Edges) BuildGraph(string floor)
    {
        var locations = ReferenceCatalog.Locations(floor);
        var rooms = locations.Where(x => x.RoomPxX is not null).ToArray();
        var corridorPoints = locations.Where(x => x.Kind == LocationKind.Corridor).OrderBy(x => x.Code).ToList();
        var allNodes = locations.Select(x => new Node(x.Code, x.PxX, x.PxY, x.Kind == LocationKind.Corridor ? NodeType.Waypoint : (x.IsStation ? NodeType.Charger : NodeType.Stop))).ToList();
        var edges = new List<(string, string)>();
        
        var byCode = allNodes.ToDictionary(x => x.Code);
        
        foreach (var location in locations)
        {
            if (location.Kind == LocationKind.Corridor) continue;
            
            if (location.RoomPxX is not null)
            {
                var nearest = corridorPoints
                    .Where(cp => {
                        var dx = Math.Abs(cp.PxX - location.PxX);
                        var dy = Math.Abs(cp.PxY - location.PxY);
                        return dx <= 250 && dy <= 150;
                    })
                    .OrderBy(cp => Math.Abs(cp.PxX - location.PxX) + Math.Abs(cp.PxY - location.PxY))
                    .FirstOrDefault();
                if (nearest is not null)
                {
                    edges.Add((location.Code, nearest.Code));
                }
            }
            else
            {
                var host = rooms
                    .Where(r => Math.Abs(r.PxX - location.PxX) < 100 && Math.Abs(r.PxY - location.PxY) < 100)
                    .OrderBy(r => Math.Abs(r.PxX - location.PxX) + Math.Abs(r.PxY - location.PxY))
                    .FirstOrDefault();
                if (host is not null)
                {
                    edges.Add((location.Code, host.Code));
                }
                else
                {
                    var nearest = corridorPoints
                        .Where(cp => {
                            var dx = Math.Abs(cp.PxX - location.PxX);
                            var dy = Math.Abs(cp.PxY - location.PxY);
                            return dx <= 250 && dy <= 150;
                        })
                        .OrderBy(cp => Math.Abs(cp.PxX - location.PxX) + Math.Abs(cp.PxY - location.PxY))
                        .FirstOrDefault();
                    if (nearest is not null)
                    {
                        edges.Add((location.Code, nearest.Code));
                    }
                }
            }
        }
        
        for (int i = 0; i < corridorPoints.Count - 1; i++)
        {
            edges.Add((corridorPoints[i].Code, corridorPoints[i + 1].Code));
        }
        
        return (allNodes, edges);
    }

    /// <summary>Returns true when a new version was published.</summary>
    internal static async Task<bool> EnsurePublishedAsync(RobotMissionDbContext db, Zone zone)
    {
        var maps = await db.MapVersions.Where(x => x.ZoneId == zone.Id).ToListAsync();
        var published = maps.SingleOrDefault(x => x.Status == MapVersionStatus.Published);
        var marker = published is null ? null : SeedMarker(published);
        if (marker == ReferenceCatalog.Marker) return false;
        if (published is not null && marker != ReferenceCatalog.LegacyMarker)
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
