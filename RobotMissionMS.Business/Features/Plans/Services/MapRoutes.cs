using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Shortest distances in metres on a published map (Dijkstra, blocked edges left out), like gd() of engine.js.</summary>
public sealed class MapRoutes
{
    /// <summary>The ports of a charging station lie up to two metres from its point on the map.</summary>
    private const double AtHomeMeters = 3;

    private readonly Dictionary<string, (double X, double Y)> nodes;
    private readonly Dictionary<string, List<(string To, double Length)>> edges = [];
    private readonly Dictionary<string, (Dictionary<string, double> Distance, Dictionary<string, string> Previous)> fromCache = [];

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
        if (From(from).Distance.TryGetValue(to, out var length)) return length;
        return nodes.TryGetValue(from, out var a) && nodes.TryGetValue(to, out var b) ? Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) : 0;
    }

    /// <summary>Length of the way through these points in this order; a missing point is passed over.</summary>
    public double Length(IEnumerable<string?> points)
    {
        double total = 0; string? at = null;
        foreach (var point in points.OfType<string>()) { if (at is not null) total += Distance(at, point); at = point; }
        return total;
    }

    /// <summary>False when a locked edge (D3) or a missing node leaves no way between the two points.</summary>
    public bool Reachable(string from, string to) => from == to || From(from).Distance.ContainsKey(to);

    /// <summary>Nodes of the shortest way, both ends included, with their coordinates in metres; null when there is no way.</summary>
    public IReadOnlyList<(string Code, double X, double Y)>? Path(string from, string to)
    {
        if (!nodes.ContainsKey(from) || !Reachable(from, to)) return null;
        var previous = From(from).Previous;
        var codes = new List<string> { to };
        while (codes[^1] != from) codes.Add(previous[codes[^1]]);
        codes.Reverse();
        return codes.Select(code => (code, nodes[code].X, nodes[code].Y)).ToList();
    }

    /// <summary>
    /// Node the way of a new trip begins at: home while the robot stands there, or never told its position. A robot that was brought back into service
    /// can stand anywhere on the floor: it begins at the better end of the corridor section it stands on. Sent from its home, it would drive there
    /// in a straight line, through the walls.
    /// </summary>
    public string Start(string? home, double? robotX, double? robotY, string firstStop)
    {
        if (robotX is not { } x || robotY is not { } y || home is not null && nodes.TryGetValue(home, out var station) && Away(station) <= AtHomeMeters) return home ?? firstStop;
        var ends = edges.SelectMany(edge => edge.Value.Select(link => (From: edge.Key, link.To))).Select(edge => (edge.From, edge.To, Away: ToSection(nodes[edge.From], nodes[edge.To])))
            .OrderBy(edge => edge.Away).Select(edge => new[] { edge.From, edge.To }).FirstOrDefault() ?? [];
        return ends.Where(end => Reachable(end, firstStop)).OrderBy(end => Away(nodes[end]) + Distance(end, firstStop)).FirstOrDefault() ?? home ?? firstStop;

        double Away((double X, double Y) node) => Math.Sqrt(Math.Pow(node.X - x, 2) + Math.Pow(node.Y - y, 2));
        double ToSection((double X, double Y) a, (double X, double Y) b)
        {
            var (dx, dy) = (b.X - a.X, b.Y - a.Y);
            var along = dx == 0 && dy == 0 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / (dx * dx + dy * dy), 0, 1);
            return Away((a.X + along * dx, a.Y + along * dy));
        }
    }

    private void Link(string from, string to, double length)
    {
        if (!edges.TryGetValue(from, out var list)) edges[from] = list = [];
        list.Add((to, length));
    }

    private (Dictionary<string, double> Distance, Dictionary<string, string> Previous) From(string start)
    {
        if (fromCache.TryGetValue(start, out var known)) return known;
        var distance = new Dictionary<string, double> { [start] = 0 };
        var previous = new Dictionary<string, string>();
        var queue = new PriorityQueue<string, double>();
        queue.Enqueue(start, 0);
        while (queue.TryDequeue(out var node, out var at))
        {
            if (at > distance[node]) continue;
            foreach (var (to, length) in edges.GetValueOrDefault(node) ?? [])
                if (at + length < distance.GetValueOrDefault(to, double.PositiveInfinity)) { distance[to] = at + length; previous[to] = node; queue.Enqueue(to, at + length); }
        }
        return fromCache[start] = (distance, previous);
    }
}
