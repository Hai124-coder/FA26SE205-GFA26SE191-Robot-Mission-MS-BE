namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>
/// "path" and "returnPath" of an MQTT order (contracts/mqtt.md): every node the robot drives through on the published map,
/// locked edges left out; a stop carries the stopSeq of its stops[] entry. Coordinates are metres, as in simulator/map/&lt;floor&gt;.json.
/// </summary>
public static class RobotPaths
{
    public sealed record Leg(IReadOnlyList<Dictionary<string, object>> Path, IReadOnlyList<Dictionary<string, object>> ReturnPath);

    /// <summary>Start → every stop in order, then back home. Null when one part has no way (a locked edge cuts it off).</summary>
    public static Leg? Build(MapRoutes routes, string start, IEnumerable<(int Seq, string Node)> stops, string? home)
    {
        var path = new List<Dictionary<string, object>>();
        var at = start;
        foreach (var (seq, node) in stops)
        {
            var part = routes.Path(at, node);
            if (part is null) return null;
            foreach (var point in path.Count == 0 ? part : part.Skip(1)) path.Add(Point(point));
            if (part.Count == 1 && path.Count > 1) path.Add(Point(part[0]));
            path[^1]["stopSeq"] = seq;
            at = node;
        }
        var back = home is null ? [] : routes.Path(at, home);
        return back is null ? null : new Leg(path, back.Select(Point).ToList());
    }

    private static Dictionary<string, object> Point((string Code, double X, double Y) node) =>
        new() { ["nodeId"] = node.Code, ["x"] = Math.Round(node.X, 2), ["y"] = Math.Round(node.Y, 2) };
}
