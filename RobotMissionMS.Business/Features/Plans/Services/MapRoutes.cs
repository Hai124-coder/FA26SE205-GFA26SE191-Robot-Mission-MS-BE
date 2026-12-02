using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Shortest distances in metres on a published map (Dijkstra, blocked edges left out), like gd() of engine.js.</summary>
public sealed class MapRoutes
{
    private readonly Dictionary<string, (double X, double Y)> nodes;
    private readonly Dictionary<string, List<(string To, double Length)>> edges = [];
    private readonly Dictionary<string, Dictionary<string, double>> fromCache = [];

    private MapRoutes(Dictionary<string, (double X, double Y)> nodes, IEnumerable<(string From, string To, double Length, bool Both)> links)
    {
        this.nodes = nodes;
        foreach (var (from, to, length, both) in links)
        {
            Link(from, to, length);
            if (both) Link(to, from, length);
        }
    }

    public static MapRoutes Empty { get; } = new([], []);

    public static async Task<MapRoutes> LoadAsync(RobotMissionDbContext db, Guid? mapVersionId, CancellationToken ct)
    {
        if (mapVersionId is not { } id) return Empty;
        var nodes = await db.MapNodes.AsNoTracking().Where(node => node.MapVersionId == id)
            .ToDictionaryAsync(node => node.Code, node => (node.CoordX, node.CoordY), ct);
        var links = await db.MapEdges.AsNoTracking().Where(edge => edge.MapVersionId == id && !edge.IsBlocked)
            .Select(edge => new { From = edge.FromNode.Code, To = edge.ToNode.Code, edge.DistanceMeters, edge.IsBidirectional }).ToListAsync(ct);
        return new MapRoutes(nodes, links.Select(link => (link.From, link.To, link.DistanceMeters, link.IsBidirectional)));
    }

    /// <summary>A point that cannot be reached counts as the straight line, an unknown point as 0 (as in engine.js).</summary>
    public double Distance(string from, string to)
    {
        if (from == to) return 0;
        if (From(from).TryGetValue(to, out var length)) return length;
        return nodes.TryGetValue(from, out var a) && nodes.TryGetValue(to, out var b) ? Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) : 0;
    }

    private void Link(string from, string to, double length)
    {
        if (!edges.TryGetValue(from, out var list)) edges[from] = list = [];
        list.Add((to, length));
    }

    private Dictionary<string, double> From(string start)
    {
        if (fromCache.TryGetValue(start, out var known)) return known;
        var distance = new Dictionary<string, double> { [start] = 0 };
        var queue = new PriorityQueue<string, double>();
        queue.Enqueue(start, 0);
        while (queue.TryDequeue(out var node, out var at))
        {
            if (at > distance[node]) continue;
            foreach (var (to, length) in edges.GetValueOrDefault(node) ?? [])
                if (at + length < distance.GetValueOrDefault(to, double.PositiveInfinity)) { distance[to] = at + length; queue.Enqueue(to, at + length); }
        }
        return fromCache[start] = distance;
    }
}
