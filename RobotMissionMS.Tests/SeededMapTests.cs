using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.Seeder;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>The seeded hospital floors: routes stay in the corridors, and an older seeded database takes the new map.</summary>
[Collection("api")]
public sealed class SeededMapTests(ApiFixture api)
{
    private const string MarkerV2 = "RMMS reference seed v2; values from frontend engine.js.";

    private sealed record Room(string Code, double X, double Y, double W, double H)
    {
        internal bool Holds(double x, double y) => x >= X && x <= X + W && y >= Y && y <= Y + H;
        internal bool HasInside(double x, double y) => x > X && x < X + W && y > Y && y < Y + H;
    }

    [Theory]
    [InlineData("F2")]
    [InlineData("F3")]
    public async Task Every_route_of_a_seeded_floor_stays_in_the_corridors(string floor)
    {
        var map = (await (await api.LoginAsync("Supervisor1")).GetAsync($"/floors/{floor}/map")).Body!;
        var rooms = map["locations"]!.AsArray().Where(x => x!["room"] is JsonObject).Select(x =>
        {
            var r = x!["room"]!;
            return new Room(x["code"]!.ToString(), (double)r["x"]!, (double)r["y"]!, (double)r["w"]!, (double)r["h"]!);
        }).ToList();
        var nodes = map["nodes"]!.AsArray().ToDictionary(x => x!["code"]!.ToString(), x => ((double)x!["x"]!, (double)x["y"]!));
        var edges = map["edges"]!.AsArray().Select(x => (From: x!["from"]!.ToString(), To: x["to"]!.ToString())).ToList();
        var (width, height) = ((double)map["sizeM"]![0]! * 10, (double)map["sizeM"]![1]! * 10);

        Assert.All(rooms, r => Assert.True(r.X >= 0 && r.Y >= 0 && r.X + r.W <= width && r.Y + r.H <= height, $"{r.Code} is outside the floor."));
        foreach (var (a, i) in rooms.Select((r, i) => (r, i)))
            foreach (var b in rooms.Skip(i + 1))
                Assert.False(a.X < b.X + b.W && b.X < a.X + a.W && a.Y < b.Y + b.H && b.Y < a.Y + a.H, $"{a.Code} overlaps {b.Code}.");
        Assert.All(rooms, r => Assert.True(r.Holds(nodes[r.Code].Item1, nodes[r.Code].Item2), $"The stop of {r.Code} is outside its room."));
        Assert.All(rooms, r =>
        {
            // Robots wait just inside the door (0.8 m from the wall), not in the middle of the room among the beds.
            var (x, y) = nodes[r.Code];
            var wall = new[] { x - r.X, r.X + r.W - x, y - r.Y, r.Y + r.H - y }.Min();
            Assert.True(wall is >= 5 and <= 10, $"The stop of {r.Code} is {wall / 10:0.#} m from the nearest wall, not just inside the door.");
            var exit = edges.Where(e => e.From == r.Code || e.To == r.Code).Select(e => e.From == r.Code ? e.To : e.From)
                .Select(code => nodes[code]).Where(p => !r.Holds(p.Item1, p.Item2)).ToList();
            Assert.All(exit, p => Assert.True(Math.Abs(p.Item1 - x) < 0.01 || Math.Abs(p.Item2 - y) < 0.01, $"{r.Code} leaves its room at an angle, not straight out of the door."));
        });

        foreach (var (from, to) in edges)
        {
            var (x1, y1) = nodes[from];
            var (x2, y2) = nodes[to];
            foreach (var room in rooms.Where(r => !r.Holds(x1, y1) && !r.Holds(x2, y2)))
                for (var t = 0.01; t < 1; t += 0.01)
                    Assert.False(room.HasInside(x1 + (x2 - x1) * t, y1 + (y2 - y1) * t), $"Edge {from}-{to} cuts through {room.Code}.");
        }

        var reached = new HashSet<string> { nodes.Keys.First() };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (from, to) in edges)
                if (reached.Contains(from) != reached.Contains(to)) grew = reached.Add(reached.Contains(from) ? to : from) || grew;
        }
        Assert.Equal(nodes.Keys.Order(), reached.Order());
    }

    [Fact]
    public async Task A_database_seeded_with_the_old_map_takes_the_new_map_and_room_boxes()
    {
        int before = 0;
        await api.DbAsync(async db =>
        {
            var map = await db.MapVersions.SingleAsync(x => x.Zone.Code == "F3" && x.Status == MapVersionStatus.Published);
            before = map.VersionNo;
            var source = JsonNode.Parse(map.SourceJson)!.AsObject();
            source["seed"] = MarkerV2;
            map.SourceJson = source.ToJsonString();
            var room = await db.Locations.SingleAsync(x => x.Code == "F3-OBS");
            (room.RectX, room.Description) = (1, MarkerV2);
            await db.SaveChangesAsync();
        });

        await api.DbAsync(db => new ReferenceDataSeeder(db, ApiFixture.Password).RunAsync());

        var after = await api.DbAsync(async db => (
            Version: await db.MapVersions.Where(x => x.Zone.Code == "F3" && x.Status == MapVersionStatus.Published).Select(x => x.VersionNo).SingleAsync(),
            RectX: await db.Locations.Where(x => x.Code == "F3-OBS").Select(x => x.RectX).SingleAsync()));
        Assert.Equal((before + 1, 72d), (after.Version, after.RectX));
        var obs = (await (await api.LoginAsync("Supervisor1")).GetAsync("/floors/F3/map")).Body!["locations"]!.AsArray()
            .Single(x => x!["code"]!.ToString() == "F3-OBS")!;
        Assert.Equal(720, (double)obs["room"]!["x"]!);
    }
}
