using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>SC-03, SC-04 and SC-18: saveFloor(), floorDelDo(), saveLoc(), locDelDo() of engine.js and the navigation map (docs/03 D1–D4).</summary>
[Collection("api")]
public sealed class FloorMapAdminTests(ApiFixture api) : IAsyncLifetime
{
    private static int lastFloorNo = 99;
    private readonly List<string> floors = [];
    private ApiClient admin = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        admin = await api.AdminAsync();
    }

    /// <summary>A test that fails half way leaves no active test floor behind (CatalogTests expects only F2 and F3).</summary>
    public async Task DisposeAsync()
    {
        foreach (var code in floors) await admin.DeleteAsync($"/floors/{code}");
    }

    /// <summary>Unique in a test run: the deleted floors keep their codes.</summary>
    private string NewFloorCode()
    {
        var code = "T" + Interlocked.Increment(ref lastFloorNo);
        floors.Add(code);
        return code;
    }

    private static List<string> Codes(JsonNode? list) => list!.AsArray().Select(item => item!["code"]!.ToString()).ToList();
    private static List<string> References(ApiReply reply) => reply.Body!["references"]!.AsArray().Select(item => item!.ToString()).ToList();

    private async Task<string> CopyOfF2Async()
    {
        var code = NewFloorCode();
        var created = await admin.PostAsync("/floors", new { code, name = $"Tầng thử {code}", copyFrom = "F2" });
        Assert.Equal(201, created.Status);
        return code;
    }

    /// <summary>The published map of the floor as an upload file, in metres, changed by edit.</summary>
    private async Task<byte[]> MapFileAsync(string floor, Action<JsonArray, JsonArray>? edit = null)
    {
        var map = (await admin.GetAsync($"/floors/{floor}/map")).Body!;
        var nodes = new JsonArray(map["nodes"]!.AsArray().Select(node => (JsonNode)new JsonObject
        {
            ["code"] = node!["code"]!.ToString(), ["nodeType"] = node["type"]!.ToString(),
            ["x"] = Math.Round((double)node["x"]! / 10, 2), ["y"] = Math.Round((440 - (double)node["y"]!) / 10, 2)
        }).ToArray());
        var edges = new JsonArray(map["edges"]!.AsArray().Select(edge => (JsonNode)new JsonObject
        {
            ["from"] = edge!["from"]!.ToString(), ["to"] = edge["to"]!.ToString(), ["distanceMeters"] = Math.Max(0.1, (double)edge["length"]!)
        }).ToArray());
        edit?.Invoke(nodes, edges);
        var (width, height) = await api.DbAsync(db => db.MapVersions.Where(version => version.Zone.Code == floor && version.Status == MapVersionStatus.Published)
            .Select(version => new ValueTuple<double, double>(version.WidthM, version.HeightM)).SingleAsync());
        return Encoding.UTF8.GetBytes(new JsonObject { ["widthM"] = width, ["heightM"] = height, ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
    }

    private async Task<string> MaintenanceAsync(string floor, bool enabled) =>
        (await admin.PostAsync($"/floors/{floor}/maintenance", new { enabled })).Body!["operationMode"]!.ToString();

    private async Task<int> DraftAsync(string floor, byte[] file)
    {
        var draft = await admin.UploadAsync($"/floors/{floor}/map-versions", file, "ban-do.json");
        Assert.Equal(201, draft.Status);
        return (int)draft.Body!["version"]!["version"]!;
    }

    [Fact]
    public async Task Only_the_administrator_changes_floors_maps_locations_and_stations()
    {
        foreach (var user in new[] { "Operator1", "Supervisor1" })
        {
            var client = await api.LoginAsync(user);
            Assert.Equal(403, (await client.PostAsync("/floors", new { code = "F9", name = "Tầng 9" })).Status);
            Assert.Equal(403, (await client.DeleteAsync("/floors/F2")).Status);
            Assert.Equal(403, (await client.GetAsync("/floors/F2/map-versions")).Status);
            Assert.Equal(403, (await client.PatchAsync("/floors/F2/edges/F2-ICU~J:F2-ICU", new { blocked = true })).Status);
            Assert.Equal(403, (await client.PostAsync("/floors/F2/maintenance", new { enabled = true })).Status);
            Assert.Equal(403, (await client.PostAsync("/locations", new { code = "F2-X", name = "X", floor = "F2", kind = "DEPT", x = 10, y = 10 })).Status);
            Assert.Equal(403, (await client.DeleteAsync("/locations/F2-ICU")).Status);
            Assert.Equal(403, (await client.PatchAsync("/charging-stations/F2-CS-PH", new { capacity = 3 })).Status);
        }

        var oper = await api.LoginAsync("Operator1");
        Assert.Null(((await oper.GetAsync("/floors")).Body!["items"]![0]!["usage"]));
        var cs = (await oper.GetAsync("/locations")).Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == "F2-CS-PH")!;
        Assert.Null(cs["usedBy"]);
        Assert.Null(cs["blockers"]);
        Assert.Equal(["F2"], (await oper.GetAsync("/charging-stations")).Body!["items"]!.AsArray().Select(item => item!["floor"]!.ToString()).Distinct());
    }

    [Fact]
    public async Task SaveFloor_checks_in_the_order_of_the_engine_and_copies_a_floor()
    {
        (await admin.PostAsync("/floors", new { code = "F9", name = " " })).IsProblem(400, "VALIDATION", "Nhập tên tầng");
        (await admin.PostAsync("/floors", new { code = "F9", name = "tầng 2 — khối nội" })).IsProblem(409, "FLOOR_DUPLICATE_NAME", "Đã có tầng trùng tên");
        (await admin.PostAsync("/floors", new { code = "F 9", name = "Tầng 9" }))
            .IsProblem(400, "VALIDATION", "Mã tầng gồm 1 đến 8 ký tự: chữ, số, gạch dưới hoặc gạch ngang (VD: F4)");
        (await admin.PostAsync("/floors", new { code = "f2", name = "Tầng 9" })).IsProblem(409, "FLOOR_DUPLICATE_CODE", "Mã tầng đã tồn tại");

        var code = NewFloorCode();
        var created = await admin.PostAsync("/floors", new { code = code.ToLowerInvariant(), name = $"Tầng thử {code}", copyFrom = "F2" });
        Assert.Equal(201, created.Status);
        Assert.Equal((code, "NORMAL"), (created.Body!["floor"]!["code"]!.ToString(), created.Body["floor"]!["mode"]!.ToString()));
        var source = (await admin.GetAsync("/floors/F2/map")).Body!;
        var copy = (await admin.GetAsync($"/floors/{code}/map")).Body!;
        Assert.Equal((int)created.Body["copied"]!, copy["locations"]!.AsArray().Count);
        Assert.Equal(source["locations"]!.AsArray().Count, copy["locations"]!.AsArray().Count);
        Assert.All(Codes(copy["locations"]), value => Assert.StartsWith(code + "-", value));
        Assert.Equal(source["nodes"]!.AsArray().Count, copy["nodes"]!.AsArray().Count);
        Assert.Equal(source["edges"]!.AsArray().Count, copy["edges"]!.AsArray().Count);

        Assert.False((await admin.PutAsync($"/floors/{code}", new { name = $"Tầng thử {code}" })).Body!["changed"]!.GetValue<bool>());
        (await admin.PutAsync($"/floors/{code}", new { name = "Tầng 3 — Khối Ngoại" })).IsProblem(409, "FLOOR_DUPLICATE_NAME", "Đã có tầng trùng tên");
        (await admin.PutAsync("/floors/F9", new { name = "Tầng 9" })).IsProblem(404, "NOT_FOUND", "Tầng không còn tồn tại");

        (await admin.PutAsync($"/floors/{code}", new { background = "khong-phai-anh" })).IsProblem(400, "VALIDATION", "Chỉ nhận file ảnh (PNG, JPG, SVG)");
        (await admin.PutAsync($"/floors/{code}", new { background = "data:image/png;base64," + new string('A', 3_000_000) }))
            .IsProblem(413, "PAYLOAD_TOO_LARGE", "Ảnh lớn hơn 2 MB. Hãy giảm kích thước rồi tải lại.");
        var picture = "data:image/png;base64,iVBORw0KGgo=";
        Assert.True((await admin.PutAsync($"/floors/{code}", new { background = picture })).Body!["changed"]!.GetValue<bool>());
        Assert.Equal(picture, (await admin.GetAsync($"/floors/{code}/map")).Body!["background"]!.ToString());
        var listed = (await admin.GetAsync("/floors")).Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == code)!;
        Assert.True(listed["hasBackground"]!.GetValue<bool>());
        Assert.Equal(copy["locations"]!.AsArray().Count, (int)listed["usage"]!["locations"]!);
        await admin.PutAsync($"/floors/{code}", new { background = "" });
        Assert.Null((await admin.GetAsync($"/floors/{code}/map")).Body!["background"]);

        Assert.Equal(204, (await admin.DeleteAsync($"/floors/{code}")).Status);
        Assert.DoesNotContain(code, Codes((await admin.GetAsync("/floors")).Body!["items"]));
        Assert.Empty((await admin.GetAsync($"/locations?floor={code}")).Body!["items"]!.AsArray());
        (await admin.DeleteAsync($"/floors/{code}")).IsProblem(404, "NOT_FOUND", "Tầng không còn tồn tại");
    }

    [Fact]
    public async Task A_floor_with_robots_is_not_deleted()
    {
        var refused = await admin.DeleteAsync("/floors/F2");
        refused.IsProblem(409, "FLOOR_IN_USE", "Không thể xoá tầng này");
        Assert.Equal(["Còn 5 robot gắn với tầng này. Ngừng dùng robot trước."], References(refused));
        Assert.Contains("F2", Codes((await admin.GetAsync("/floors")).Body!["items"]));
    }

    [Fact]
    public async Task A_new_map_keeps_the_webots_world_and_the_locations()
    {
        var floor = await CopyOfF2Async();
        (await admin.UploadAsync($"/floors/{floor}/map-versions", "{"u8.ToArray(), "ban-do.json")).IsProblem(400, "MAP_INVALID", "File bản đồ chưa hợp lệ: Không đọc được nội dung JSON");
        var broken = await admin.UploadAsync($"/floors/{floor}/map-versions", await MapFileAsync(floor, (_, edges) => edges.Add(new JsonObject
            { ["from"] = $"{floor}-ICU", ["to"] = "KHONG-CO", ["distanceMeters"] = 3 })), "ban-do.json");
        broken.IsProblem(400, "MAP_INVALID", $"File bản đồ chưa hợp lệ: Đoạn {floor}-ICU → KHONG-CO trỏ tới điểm không có.");

        var moved = await DraftAsync(floor, await MapFileAsync(floor, (nodes, _) =>
            nodes.Single(node => node!["code"]!.ToString() == $"{floor}-ICU")!["x"] = 3.5));
        var refused = await admin.PostAsync($"/floors/{floor}/map-versions/{moved}/publish");
        refused.IsProblem(409, "MAP_WORLD_MISMATCH");
        Assert.Equal([$"{floor}-ICU"], References(refused));

        var missing = await DraftAsync(floor, await MapFileAsync(floor, (nodes, edges) =>
        {
            nodes.Remove(nodes.Single(node => node!["code"]!.ToString() == $"{floor}-CARD"));
            foreach (var edge in edges.Where(edge => edge!["from"]!.ToString() == $"{floor}-CARD" || edge!["to"]!.ToString() == $"{floor}-CARD").ToList()) edges.Remove(edge);
        }));
        var lost = await admin.PostAsync($"/floors/{floor}/map-versions/{missing}/publish");
        lost.IsProblem(409, "MAP_NODE_IN_USE", $"Bản đồ mới thiếu điểm của vị trí đang dùng: {floor}-CARD");

        var file = await MapFileAsync(floor, (nodes, edges) =>
        {
            nodes.Add(new JsonObject { ["code"] = $"{floor}-NEW", ["nodeType"] = "STOP", ["x"] = 50, ["y"] = 30 });
            edges.Add(new JsonObject { ["from"] = $"{floor}-NEW", ["to"] = $"J:{floor}-ICU", ["distanceMeters"] = 8 });
        });
        var added = await admin.UploadAsync($"/floors/{floor}/map-versions", file, "ban-do.json");
        Assert.Contains(added.Body!["warnings"]!.AsArray(), warning => warning!.ToString().Contains($"{floor}-NEW"));
        var version = (int)added.Body!["version"]!["version"]!;
        await MaintenanceAsync(floor, true);
        var published = await admin.PostAsync($"/floors/{floor}/map-versions/{version}/publish");
        Assert.Equal((200, "PUBLISHED"), (published.Status, (published.Status == 200 ? published.Body!["status"] : published.Body!["type"])!.ToString()));
        (await admin.PostAsync($"/floors/{floor}/map-versions/{version}/publish")).IsProblem(409, "MAP_VERSION_NOT_DRAFT", "Chỉ phát hành được bản nháp");
        var map = (await admin.GetAsync($"/floors/{floor}/map")).Body!;
        Assert.Equal(version, (int)map["version"]!);
        Assert.Contains($"{floor}-NEW", Codes(map["nodes"]));
        var history = (await admin.GetAsync($"/floors/{floor}/map-versions")).Body!["items"]!.AsArray();
        Assert.Equal(["PUBLISHED", "DRAFT", "DRAFT", "ARCHIVED"], history.Select(item => item!["status"]!.ToString()));

        // The new stop takes a location clicked near it (500, 140 px), once.
        var location = await admin.PostAsync("/locations", new { code = $"{floor}-MOI", name = "Điểm mới", floor, kind = "DEPT", x = 505, y = 138 });
        Assert.Equal((201, 500.0, 140.0), (location.Status, (double)location.Body!["x"]!, (double)location.Body["y"]!));
        (await admin.PostAsync("/locations", new { code = $"{floor}-MOI2", name = "Điểm mới 2", floor, kind = "DEPT", x = 505, y = 138 }))
            .IsProblem(400, "MAP_NODE_NOT_FOUND", "Chưa có điểm dừng trên bản đồ ở chỗ này; tải bản đồ có điểm này trước");

        Assert.Equal(204, (await admin.DeleteAsync($"/floors/{floor}")).Status);
    }

    [Fact]
    public async Task A_new_map_waits_for_maintenance_mode_and_for_the_last_trip()
    {
        var floor = await CopyOfF2Async();
        var version = await DraftAsync(floor, await MapFileAsync(floor, (nodes, edges) =>
        {
            nodes.Add(new JsonObject { ["code"] = $"{floor}-NEW", ["nodeType"] = "STOP", ["x"] = 50, ["y"] = 30 });
            edges.Add(new JsonObject { ["from"] = $"{floor}-NEW", ["to"] = $"J:{floor}-ICU", ["distanceMeters"] = 8 });
        }));
        async Task RefusedAsync(string reason)
        {
            (await admin.PostAsync($"/floors/{floor}/map-versions/{version}/publish")).IsProblem(409, "MAP_NEEDS_MAINTENANCE", reason);
            Assert.Equal(1, (int)(await admin.GetAsync($"/floors/{floor}/map")).Body!["version"]!);
            var versions = (await admin.GetAsync($"/floors/{floor}/map-versions")).Body!["items"]!.AsArray();
            Assert.Equal(["DRAFT", "PUBLISHED"], versions.Select(item => item!["status"]!.ToString()));
        }
        await RefusedAsync("Tầng đang nhận chuyến mới nên chưa phát hành được. Bấm “Bảo trì tầng” rồi phát hành lại.");

        var trip = await api.DbAsync(async db =>
        {
            var running = new Trip
            {
                Id = Guid.NewGuid(), Kind = TripKind.Delivery, Status = TripStatus.InProgress, CreatedAt = DateTime.UtcNow, DispatchedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow,
                ZoneId = await db.Zones.Where(zone => zone.Code == floor).Select(zone => zone.Id).SingleAsync(),
                RobotId = await db.Robots.Where(robot => robot.RobotCode == "MED-01").Select(robot => robot.Id).SingleAsync(),
                MapVersionId = await db.MapVersions.Where(map => map.Zone.Code == floor && map.VersionNo == 1).Select(map => map.Id).SingleAsync()
            };
            db.Trips.Add(running);
            await db.SaveChangesAsync();
            return running.Id;
        });
        await RefusedAsync("Tầng đang có 1 chuyến chạy nên chưa phát hành được. Bấm “Bảo trì tầng”, chờ các chuyến này xong rồi phát hành.");
        Assert.Equal("DRAINING", await MaintenanceAsync(floor, true));
        await RefusedAsync("Còn 1 chuyến đang chạy trên tầng. Chờ các chuyến này xong rồi phát hành.");

        // Nobody switches the mode when the last trip ends: the floor is in maintenance from then on, and the map can be published.
        await api.DbAsync(db => db.Trips.Where(value => value.Id == trip).ExecuteUpdateAsync(set => set.SetProperty(value => value.Status, TripStatus.Completed)
            .SetProperty(value => value.CompletedAt, DateTime.UtcNow)));
        Assert.Equal("MAINTENANCE", (await admin.GetAsync("/floors")).Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == floor)!["mode"]!.ToString());
        Assert.Equal(200, (await admin.PostAsync($"/floors/{floor}/map-versions/{version}/publish")).Status);
        Assert.Equal(version, (int)(await admin.GetAsync($"/floors/{floor}/map")).Body!["version"]!);
        Assert.Equal("NORMAL", await MaintenanceAsync(floor, false));
    }

    [Fact]
    public async Task The_first_map_of_a_new_floor_needs_no_maintenance_mode()
    {
        var floor = NewFloorCode();
        Assert.Equal(201, (await admin.PostAsync("/floors", new { code = floor, name = $"Tầng thử {floor}" })).Status);
        var version = await DraftAsync(floor, await MapFileAsync("F2"));
        Assert.Equal(200, (await admin.PostAsync($"/floors/{floor}/map-versions/{version}/publish")).Status);
        Assert.Equal(version, (int)(await admin.GetAsync($"/floors/{floor}/map")).Body!["version"]!);
    }

    [Fact]
    public async Task Publishing_one_version_after_another_always_succeeds()
    {
        var floor = await CopyOfF2Async();
        await MaintenanceAsync(floor, true);
        for (var i = 1; i <= 6; i++)
        {
            var version = await DraftAsync(floor, await MapFileAsync(floor, (nodes, edges) =>
            {
                nodes.Add(new JsonObject { ["code"] = $"{floor}-N{i}", ["nodeType"] = "STOP", ["x"] = 40 + i * 2, ["y"] = 30 });
                edges.Add(new JsonObject { ["from"] = $"{floor}-N{i}", ["to"] = $"J:{floor}-ICU", ["distanceMeters"] = 8 });
            }));
            var published = await admin.PostAsync($"/floors/{floor}/map-versions/{version}/publish");
            Assert.Equal((i, 200, "PUBLISHED"), (i, published.Status, (published.Status == 200 ? published.Body!["status"] : published.Body!["type"])!.ToString()));
        }
        var history = (await admin.GetAsync($"/floors/{floor}/map-versions")).Body!["items"]!.AsArray();
        Assert.Equal(["PUBLISHED", "ARCHIVED", "ARCHIVED", "ARCHIVED", "ARCHIVED", "ARCHIVED", "ARCHIVED"], history.Select(item => item!["status"]!.ToString()));
    }

    [Fact]
    public async Task SaveLoc_and_locDelDo_follow_the_engine()
    {
        var floor = await CopyOfF2Async();
        (await admin.PostAsync("/locations", new { code = "x", name = "Điểm", floor, kind = "DEPT", x = 1, y = 1 }))
            .IsProblem(400, "VALIDATION", "Mã gồm 2 đến 24 ký tự: chữ, số, gạch dưới hoặc gạch ngang");
        (await admin.PostAsync("/locations", new { code = $"{floor}-X", name = "", floor, kind = "DEPT", x = 1, y = 1 })).IsProblem(400, "VALIDATION", "Nhập tên vị trí");
        (await admin.PostAsync("/locations", new { code = $"{floor}-ICU", name = "Điểm", floor, kind = "DEPT", x = 1, y = 1 })).IsProblem(409, "LOCATION_DUPLICATE_CODE", "Mã vị trí đã tồn tại");
        (await admin.PostAsync("/locations", new { code = $"{floor}-X", name = "khoa nhi", floor, kind = "DEPT", x = 1, y = 1 }))
            .IsProblem(409, "LOCATION_DUPLICATE_NAME", "Tầng này đã có vị trí trùng tên");
        (await admin.PostAsync("/locations", new { code = $"{floor}-X", name = "Điểm", floor, kind = "DEPT", x = 1200, y = 1 }))
            .IsProblem(400, "VALIDATION", "Toạ độ phải nằm trong khung bản đồ: x từ 0 đến 1000, y từ 0 đến 440");
        (await admin.PostAsync("/locations", new { code = $"{floor}-X", name = "Điểm", floor, kind = "CHARGER", ports = 9, x = 1, y = 1 }))
            .IsProblem(400, "VALIDATION", "Số cổng sạc phải từ 1 đến 8");

        var renamed = await admin.PutAsync($"/locations/{floor}-ICU", new { name = "Hồi sức" });
        Assert.Equal((200, true, "Hồi sức"), (renamed.Status, renamed.Body!["changed"]!.GetValue<bool>(), renamed.Body["location"]!["name"]!.ToString()));
        Assert.False((await admin.PutAsync($"/locations/{floor}-ICU", new { name = "Hồi sức" })).Body!["changed"]!.GetValue<bool>());
        (await admin.PutAsync($"/locations/{floor}-ICU", new { name = "Khoa Nhi" })).IsProblem(409, "LOCATION_DUPLICATE_NAME", "Tầng này đã có vị trí trùng tên");
        var ports = await admin.PutAsync($"/locations/{floor}-CS-PH", new { ports = 4 });
        Assert.Equal(4, (int)ports.Body!["location"]!["ports"]!);
        (await admin.PutAsync($"/locations/{floor}-CS-PH", new { ports = 0 })).IsProblem(400, "VALIDATION", "Số cổng sạc phải từ 1 đến 8");

        Assert.Equal(204, (await admin.DeleteAsync($"/locations/{floor}-ICU")).Status);
        (await admin.DeleteAsync($"/locations/{floor}-ICU")).IsProblem(404, "NOT_FOUND", "Vị trí không còn tồn tại");
        Assert.DoesNotContain($"{floor}-ICU", Codes((await admin.GetAsync($"/floors/{floor}/map")).Body!["locations"]));
        Assert.Equal(204, (await admin.DeleteAsync($"/floors/{floor}")).Status);
    }

    [Fact]
    public async Task A_station_in_use_keeps_its_kind_and_is_not_deleted()
    {
        var station = (await admin.GetAsync("/locations?floor=F2")).Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == "F2-CS-PH")!;
        Assert.Equal(["Trạm của MED-01", "Trạm của MED-02"], station["usedBy"]!.AsArray().Select(item => item!.ToString()));
        Assert.Equal(["là trạm của MED-01", "là trạm của MED-02"], station["blockers"]!.AsArray().Select(item => item!.ToString()));
        (await admin.PutAsync("/locations/F2-CS-PH", new { kind = "DEPT" }))
            .IsProblem(409, "LOCATION_IN_USE", "Đang được dùng (Trạm của MED-01; Trạm của MED-02) nên chưa đổi loại được");
        var refused = await admin.DeleteAsync("/locations/F2-CS-PH");
        refused.IsProblem(409, "LOCATION_IN_USE", "Vị trí đang được dùng, chưa xoá được");
        Assert.Equal(["là trạm của MED-01", "là trạm của MED-02"], References(refused));

        var listed = (await admin.GetAsync("/charging-stations")).Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == "F2-CS-PH")!;
        Assert.Null(listed["id"]);
        Assert.Equal((2, "CHARGER", "F2"), ((int)listed["ports"]!, listed["kind"]!.ToString(), listed["floor"]!.ToString()));
        (await admin.PatchAsync("/charging-stations/F2-CS-PH", new { capacity = 9 })).IsProblem(400, "VALIDATION", "Số cổng sạc phải từ 1 đến 8");
        Assert.Equal(3, (int)(await admin.PatchAsync("/charging-stations/F2-CS-PH", new { capacity = 3 })).Body!["ports"]!);
        Assert.Equal(2, (int)(await admin.PatchAsync("/charging-stations/F2-CS-PH", new { capacity = 2 })).Body!["ports"]!);
    }

    [Fact]
    public async Task Maintenance_and_locked_edges_keep_a_robot_home_and_the_order_carries_its_path()
    {
        var oper = await api.LoginAsync("Operator1");
        var created = await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" });
        var code = created.Body!["tasks"]![0]!["id"]!.ToString();
        await oper.PostAsync("/dispatch/pause");
        await api.DispatchAsync();
        object chosen = new { taskIds = new[] { code } };
        try
        {
            Assert.Equal("MAINTENANCE", (await admin.PostAsync("/floors/F2/maintenance", new { enabled = true })).Body!["operationMode"]!.ToString());
            Assert.Equal("MAINTENANCE", (await admin.GetAsync("/floors")).Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == "F2")!["mode"]!.ToString());
            (await oper.PostAsync("/dispatch/robots/MED-01/go", chosen)).IsProblem(409, "FLOOR_MAINTENANCE", "Tầng đang bảo trì, chưa phát chuyến mới");
            // No robot leaves by itself either, and nothing is chosen: the map may still change.
            await oper.PostAsync("/dispatch/resume");
            await api.DispatchAsync();
            var board = (await oper.GetAsync("/dispatch")).Body!;
            Assert.Equal((true, 0, 1), (board["maintenance"]!.GetValue<bool>(), board["next"]!.AsArray().Count, board["waiting"]!.AsArray().Count));
            Assert.Equal(0, await api.DbAsync(db => db.Trips.CountAsync()));
            // The floor is not due again for a while; the end of the maintenance wakes it, so the order does not go on waiting.
            var signal = api.Services.GetRequiredService<DispatchBoard>();
            signal.TakeDue("F2", DateTime.MinValue);
            Assert.False(signal.TakeDue("F2", DateTime.MinValue));
            await admin.PostAsync("/floors/F2/maintenance", new { enabled = false });
            Assert.True(signal.TakeDue("F2", DateTime.MinValue));
            await oper.PostAsync("/dispatch/pause");
            await api.DispatchAsync();

            var locked = await admin.PatchAsync($"/floors/F2/edges/{Uri.EscapeDataString("F2-ICU~J:F2-ICU")}", new { blocked = true, reason = "Sửa sàn" });
            Assert.Equal((200, true, "Sửa sàn"), (locked.Status, locked.Body!["blocked"]!.GetValue<bool>(), locked.Body["reason"]!.ToString()));
            var edge = (await admin.GetAsync("/floors/F2/map")).Body!["edges"]!.AsArray().Single(item => item!["code"]!.ToString() == "F2-ICU~J:F2-ICU")!;
            Assert.True(edge["blocked"]!.GetValue<bool>());
            (await oper.PostAsync("/dispatch/robots/MED-01/go", chosen)).IsProblem(409, "MAP_NO_ROUTE");
            await api.DispatchAsync();
            Assert.Empty((await oper.GetAsync("/dispatch")).Body!["next"]!.AsArray());
            (await admin.PatchAsync("/floors/F2/edges/KHONG~CO", new { blocked = true })).IsProblem(404, "NOT_FOUND", "Không có đoạn đường này trên bản đồ đang dùng");
        }
        finally
        {
            await admin.PostAsync("/floors/F2/maintenance", new { enabled = false });
            await admin.PatchAsync($"/floors/F2/edges/{Uri.EscapeDataString("F2-ICU~J:F2-ICU")}", new { blocked = false });
        }

        await oper.PostAsync("/dispatch/resume");
        await api.DispatchAsync();
        var order = JsonNode.Parse(await api.DbAsync(db => db.RobotCommandOutbox.Select(command => command.PayloadJson).SingleAsync()))!;
        var path = order["path"]!.AsArray();
        Assert.Equal("F2-CS-PH", path[0]!["nodeId"]!.ToString());
        Assert.Equal(["F2-PHARM", "F2-ICU"], path.Where(step => step!["stopSeq"] is not null).Select(step => step!["nodeId"]!.ToString()));
        Assert.Equal("F2-ICU", path[^1]!["nodeId"]!.ToString());
        Assert.Equal("F2-CS-PH", order["returnPath"]!.AsArray()[^1]!["nodeId"]!.ToString());
        Assert.Contains(path, step => step!["nodeId"]!.ToString() == "J:F2-ICU");
    }
}
