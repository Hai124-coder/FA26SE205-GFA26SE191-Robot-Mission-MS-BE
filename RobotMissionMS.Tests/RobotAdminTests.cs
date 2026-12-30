using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>SC-05 and SC-14: saveRobot, saveRtype, suspendRobot, resumeRobot, retireRobot, rCharge, rMaint and rBack of engine.js by robot code.</summary>
[Collection("api")]
public sealed class RobotAdminTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient admin = null!;
    private ApiClient oper = null!;

    private static readonly object MedCart = new
    {
        name = "Xe thuốc", slots = 4, speed = 1.0m, slotKg = 5m, payload = 20m, homeLabel = "Phòng thuốc", description = "Giao thuốc và chở mẫu xét nghiệm"
    };

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        admin = await api.AdminAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<List<string>> CommandsAsync(string code) => api.DbAsync(db => db.RobotCommandOutbox.Where(command => command.Robot.RobotCode == code)
        .OrderBy(command => command.CreatedAt).Select(command => command.CommandType).ToListAsync());

    private Task<Robot> RobotAsync(string code) => api.DbAsync(db => db.Robots.AsNoTracking().SingleAsync(robot => robot.RobotCode == code));

    private static List<string> Ids(JsonNode? list) => list!.AsArray().Select(item => item!["id"]!.ToString()).ToList();

    private Task OpenIncidentAsync(string code) => api.DbAsync(async db =>
    {
        var robot = await db.Robots.SingleAsync(value => value.RobotCode == code);
        db.Alerts.Add(new Alert
        {
            Id = Guid.NewGuid(), AlertType = "OBSTACLE", Category = AlertCategory.Robot, Severity = AlertSeverity.Warning, Status = AlertStatus.Open,
            ZoneId = robot.ZoneId, RobotId = robot.Id, Message = "Phát hiện: Vật cản", CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    });

    [Fact]
    public async Task Only_the_administrator_registers_and_an_operator_stays_on_its_floor()
    {
        foreach (var client in new[] { oper, await api.LoginAsync("Supervisor1") })
        {
            Assert.Equal(403, (await client.PostAsync("/robots", new { id = "MED-77", type = "MED_CART", floor = "F2", home = "F2-CS-PH" })).Status);
            Assert.Equal(403, (await client.PutAsync("/robots/MED-01", new { home = "F2-CS-PH" })).Status);
            Assert.Equal(403, (await client.DeleteAsync("/robots/MED-01")).Status);
            Assert.Equal(403, (await client.PutAsync("/robot-types/MED_CART", MedCart)).Status);
        }
        (await oper.PostAsync("/robots/MED-03/suspend")).IsProblem(403, "FLOOR_FORBIDDEN");
        (await oper.GetAsync("/robots/MED-03")).IsProblem(403, "FLOOR_FORBIDDEN");
        Assert.Equal(403, (await admin.PostAsync("/robots/MED-01/charge")).Status);
        var guid = (await RobotAsync("MED-01")).Id;
        (await oper.GetAsync($"/robots/{guid}")).IsProblem(404, "ROBOTS_NOT_FOUND", "Robot không còn trong đội");
        Assert.Null((await oper.GetAsync("/robots")).Body!["retired"]);
    }

    [Fact]
    public async Task SaveRtype_keeps_the_slots_within_the_payload_and_every_item_within_a_slot()
    {
        object With(object? slots = null, decimal? slotKg = null, decimal? payload = null, string? name = null, decimal? speed = null) => new
        {
            name = name ?? "Xe thuốc", slots = slots ?? 4, speed = speed ?? 1.0m, slotKg = slotKg ?? 5m, payload = payload ?? 20m,
            homeLabel = "Phòng thuốc", description = "Giao thuốc và chở mẫu xét nghiệm"
        };
        (await admin.PutAsync("/robot-types/MED_CART", With(name: " "))).IsProblem(400, "VALIDATION", "Nhập tên loại robot");
        (await admin.PutAsync("/robot-types/MED_CART", With(name: "xe vật tư"))).IsProblem(409, "ROBOT_TYPES_DUPLICATE_NAME", "Đã có loại robot trùng tên");
        (await admin.PutAsync("/robot-types/MED_CART", With(speed: 5))).IsProblem(400, "VALIDATION", "Tốc độ phải từ 0,1 đến 3 m/s");
        (await admin.PutAsync("/robot-types/MED_CART", With(slots: 2.5))).IsProblem(400, "VALIDATION", "Số ngăn phải là số nguyên từ 1 đến 12");
        (await admin.PutAsync("/robot-types/MED_CART", With(slotKg: 6)))
            .IsProblem(400, "ROBOT_TYPES_PAYLOAD_EXCEEDED", "4 ngăn × 6 kg = 24 kg, vượt tải trọng 20 kg. Tăng tải trọng, giảm số ngăn hoặc giảm tải mỗi ngăn.");
        (await admin.PutAsync("/robot-types/MED_CART", With(slotKg: 4)))
            .IsProblem(409, "ROBOT_TYPES_ITEM_OVER_SLOT", "NaCl 0,9% 500 ml: 8 chai × 0,55 kg = 4,4 kg, vượt 4 kg mỗi ngăn. Giảm sức chứa của mặt hàng trước.");
        (await admin.PutAsync("/robot-types/NONE", With())).IsProblem(404, "ROBOT_TYPES_NOT_FOUND");

        Assert.False((await admin.PutAsync("/robot-types/MED_CART", MedCart)).Body!["changed"]!.GetValue<bool>());
        try
        {
            var saved = await admin.PutAsync("/robot-types/MED_CART", With(speed: 1.2m));
            Assert.True(saved.Body!["changed"]!.GetValue<bool>());
            Assert.Equal((1.2m, "Phòng thuốc", "CHARGER", 3), ((decimal)saved.Body["type"]!["speed"]!, saved.Body["type"]!["homeLabel"]!.ToString(),
                saved.Body["type"]!["homeKind"]!.ToString(), (int)saved.Body["type"]!["robotCount"]!));
            var clean = (await oper.GetAsync("/robot-types")).Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == "CLEAN_BOT")!;
            Assert.Equal(("CLEAN_STATION", "Trạm CLEAN cuối hành lang"), (clean["homeKind"]!.ToString(), clean["homeLabel"]!.ToString()));
        }
        finally { await admin.PutAsync("/robot-types/MED_CART", MedCart); }
    }

    [Theory]
    [InlineData("F2")]
    [InlineData("F3")]
    public async Task A_robot_rests_only_in_the_room_its_type_works_from(string floor)
    {
        var code = "TST-" + Random.Shared.Next(100, 999);
        foreach (var (type, own, room) in new[] { ("MED_CART", "CS-PH", "Phòng thuốc"), ("SUPPLY_CART", "CS-ST", "Kho vật tư"), ("WASTE_CART", "CS-WS", "Trạm rác") })
            foreach (var other in new[] { "CS-PH", "CS-ST", "CS-WS", "CLEAN" }.Where(point => point != own))
                (await admin.PostAsync("/robots", new { id = code, type, floor, home = $"{floor}-{other}" }))
                    .IsProblem(400, "ROBOTS_HOME_INVALID", $"Chọn điểm “{room}” của tầng {floor}");

        Assert.Equal(201, (await admin.PostAsync("/robots", new { id = code, type = "WASTE_CART", floor, home = $"{floor}-CS-WS" })).Status);
        try
        {
            (await admin.PutAsync($"/robots/{code}", new { type = "WASTE_CART", floor, home = $"{floor}-CS-PH" })).IsProblem(400, "ROBOTS_HOME_INVALID");
            (await admin.PutAsync($"/robots/{code}", new { type = "MED_CART", floor, home = $"{floor}-CS-WS" })).IsProblem(400, "ROBOTS_HOME_INVALID");
        }
        finally { Assert.Equal(204, (await admin.DeleteAsync($"/robots/{code}")).Status); }
    }

    [Fact]
    public async Task A_new_robot_waits_for_its_first_connection_and_a_deleted_code_is_not_reused()
    {
        var code = "TST-" + Random.Shared.Next(100, 999);
        (await admin.PostAsync("/robots", new { id = "M", type = "MED_CART", floor = "F2", home = "F2-CS-PH" }))
            .IsProblem(400, "VALIDATION", "Mã robot gồm 2 đến 20 ký tự: chữ, số, gạch ngang (VD: MED-04)");
        (await admin.PostAsync("/robots", new { id = "med-01", type = "MED_CART", floor = "F2", home = "F2-CS-PH" }))
            .IsProblem(409, "ROBOTS_DUPLICATE_CODE", "Mã robot đã tồn tại");
        (await admin.PostAsync("/robots", new { id = code, type = "MED_CART", floor = "F2", home = "F3-CS-PH" }))
            .IsProblem(400, "ROBOTS_HOME_INVALID", "Chọn điểm “Phòng thuốc” của tầng F2");
        (await admin.PostAsync("/robots", new { id = code, type = "MED_CART", floor = "F2", home = "F2-CLEAN" }))
            .IsProblem(400, "ROBOTS_HOME_INVALID", "Chọn điểm “Phòng thuốc” của tầng F2");

        var created = await admin.PostAsync("/robots", new { id = code.ToLowerInvariant(), type = "MED_CART", floor = "F2", home = "F2-CS-PH", note = "Xe mới" });
        Assert.Equal(201, created.Status);
        try
        {
            Assert.Equal((code, "waiting", "Xe mới"), (created.Body!["robot"]!["id"]!.ToString(), created.Body["robot"]!["displayState"]!.ToString(),
                created.Body["robot"]!["note"]!.ToString()));
            Assert.Contains(code, Ids((await oper.GetAsync("/robots")).Body!["robots"]));

            Assert.False((await admin.PutAsync($"/robots/{code}", new { type = "MED_CART", floor = "F2", home = "F2-CS-PH", note = "Xe mới" })).Body!["changed"]!.GetValue<bool>());
            var moved = await admin.PutAsync($"/robots/{code}", new { type = "MED_CART", floor = "F3", home = "F3-CS-PH", note = "Chuyển tầng" });
            Assert.True(moved.Body!["changed"]!.GetValue<bool>());
            Assert.Equal(("F3", "Chuyển tầng"), (moved.Body["robot"]!["floor"]!.ToString(), moved.Body["robot"]!["note"]!.ToString()));
        }
        finally { Assert.Equal(204, (await admin.DeleteAsync($"/robots/{code}")).Status); }

        var list = (await admin.GetAsync("/robots")).Body!;
        Assert.DoesNotContain(code, Ids(list["robots"]));
        var retired = list["retired"]!.AsArray().Single(item => item!["id"]!.ToString() == code)!;
        Assert.Equal(("MED_CART", "F3", "Tên Admin12345"), (retired["type"]!.ToString(), retired["floor"]!.ToString(), retired["by"]!.ToString()));
        (await admin.GetAsync($"/robots/{code}")).IsProblem(404, "ROBOTS_NOT_FOUND");
        (await admin.PostAsync("/robots", new { id = code, type = "MED_CART", floor = "F2", home = "F2-CS-PH" }))
            .IsProblem(409, "ROBOTS_CODE_RETIRED", "Mã này thuộc một robot đã ngừng dùng. Mở bảng “Robot đã ngừng dùng” rồi bấm “Dùng lại”.");
    }

    [Fact]
    public async Task A_retired_robot_comes_back_with_its_history_and_waits_for_its_first_state()
    {
        var code = "TST-" + Random.Shared.Next(100, 999);
        Assert.Equal(201, (await admin.PostAsync("/robots", new { id = code, type = "MED_CART", floor = "F2", home = "F2-CS-PH", note = "Giữ lại" })).Status);
        var before = await RobotAsync(code);
        (await admin.PostAsync($"/robots/{code}/restore")).IsProblem(409, "ROBOTS_NOT_RETIRED", $"{code} vẫn đang ở trong đội");
        Assert.Equal(204, (await admin.DeleteAsync($"/robots/{code}")).Status);
        try
        {
            Assert.Equal(403, (await oper.PostAsync($"/robots/{code}/restore")).Status);
            (await admin.PostAsync("/robots/TST-0/restore")).IsProblem(404, "ROBOTS_NOT_FOUND");

            var restored = await admin.PostAsync($"/robots/{code}/restore");
            Assert.Equal((200, "waiting", "F2", "Giữ lại"), (restored.Status, restored.Body!["robot"]!["displayState"]!.ToString(),
                restored.Body["robot"]!["floor"]!.ToString(), restored.Body["robot"]!["note"]!.ToString()));
            var after = await RobotAsync(code);
            Assert.Equal((before.Id, before.HomeChargingStationId, true, false), (after.Id, after.HomeChargingStationId, after.AwaitingFirstConnection, after.IsConnected));

            var list = (await admin.GetAsync("/robots")).Body!;
            Assert.Contains(code, Ids(list["robots"]));
            Assert.DoesNotContain(code, Ids(list["retired"]));
            var log = (await admin.GetAsync($"/logs?q={code}")).Body!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            Assert.Contains("Ngừng dùng robot", log);
            Assert.Contains("Dùng lại robot", log);
        }
        finally { await admin.DeleteAsync($"/robots/{code}"); }
    }

    [Fact]
    public async Task A_retired_robot_stays_out_while_its_floor_or_its_station_is_gone()
    {
        var code = "TST-" + Random.Shared.Next(100, 999);
        Assert.Equal(201, (await admin.PostAsync("/robots", new { id = code, type = "CLEAN_BOT", floor = "F3", home = "F3-CLEAN" })).Status);
        var home = (await RobotAsync(code)).HomeChargingStationId;
        Assert.Equal(204, (await admin.DeleteAsync($"/robots/{code}")).Status);
        Task StationAsync(bool active) => api.DbAsync(db => db.Locations.Where(location => location.Code == "F3-CLEAN")
            .ExecuteUpdateAsync(set => set.SetProperty(location => location.IsActive, active)));
        Task FloorAsync(bool active) => api.DbAsync(db => db.Zones.Where(zone => zone.Code == "F3").ExecuteUpdateAsync(set => set.SetProperty(zone => zone.IsActive, active)));
        try
        {
            await FloorAsync(false);
            (await admin.PostAsync($"/robots/{code}/restore")).IsProblem(409, "ROBOTS_FLOOR_DELETED", $"Tầng F3 đã bị xoá nên không dùng lại được {code}");
            await FloorAsync(true);
            await StationAsync(false);
            (await admin.PostAsync($"/robots/{code}/restore")).IsProblem(409, "ROBOTS_HOME_MISSING");
            await StationAsync(true);

            // Without the station it had, it takes one of its floor that suits its type.
            await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == code).ExecuteUpdateAsync(set => set.SetProperty(robot => robot.HomeChargingStationId, (Guid?)null)));
            Assert.Equal(200, (await admin.PostAsync($"/robots/{code}/restore")).Status);
            Assert.Equal(home, (await RobotAsync(code)).HomeChargingStationId);
        }
        finally { await StationAsync(true); await FloorAsync(true); await admin.DeleteAsync($"/robots/{code}"); }
    }

    [Fact]
    public async Task A_robot_with_history_keeps_its_type_and_floor_and_is_not_deleted_while_in_use()
    {
        await OpenIncidentAsync("MED-01");
        (await admin.PutAsync("/robots/MED-01", new { type = "MED_CART", floor = "F3", home = "F3-CS-PH" })).IsProblem(409, "ROBOTS_HAS_HISTORY");
        Assert.True((await admin.PutAsync("/robots/MED-01", new { type = "MED_CART", floor = "F2", home = "F2-CS-PH", note = "Bánh trái hơi lệch" }))
            .Body!["changed"]!.GetValue<bool>());

        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-01").ExecuteUpdateAsync(set => set.SetProperty(robot => robot.State, RobotState.OnTrip)));
        var refused = await admin.DeleteAsync("/robots/MED-01");
        refused.IsProblem(409, "ROBOTS_IN_USE", "Chưa ngừng dùng được MED-01: đang chạy chuyến, còn sự cố chưa xử lý");
        Assert.Equal(["đang chạy chuyến", "còn sự cố chưa xử lý"], refused.Body!["references"]!.AsArray().Select(item => item!.ToString()));
        Assert.Null((await RobotAsync("MED-01")).DecommissionedAt);
        await admin.PutAsync("/robots/MED-01", new { type = "MED_CART", floor = "F2", home = "F2-CS-PH", note = "" });
    }

    [Fact]
    public async Task Suspend_resume_maintenance_and_back_to_service_send_their_command_to_the_robot()
    {
        var suspended = await oper.PostAsync("/robots/MED-02/suspend");
        Assert.Equal((false, "suspended"), (suspended.Body!["pending"]!.GetValue<bool>(), suspended.Body["robot"]!["displayState"]!.ToString()));
        Assert.Equal(RobotState.Inactive, (await RobotAsync("MED-02")).State);
        (await oper.PostAsync("/robots/MED-02/suspend")).IsProblem(409, "ROBOTS_ALREADY_SUSPENDED", "MED-02 đang tạm ngưng");
        (await oper.PostAsync("/robots/MED-02/charge")).IsProblem(409, "ROBOTS_SUSPENDED", "MED-02 đang tạm ngưng");
        (await oper.PostAsync("/robots/MED-02/back-to-service")).IsProblem(409, "ROBOTS_SUSPENDED", "MED-02 đang tạm ngưng, Administrator kích hoạt lại trước");
        Assert.Equal(200, (await admin.PostAsync("/robots/MED-02/resume")).Status);
        Assert.Equal(RobotState.Available, (await RobotAsync("MED-02")).State);
        (await admin.PostAsync("/robots/MED-02/resume")).IsProblem(409, "ROBOTS_NOT_SUSPENDED");

        Assert.Equal(200, (await oper.PostAsync("/robots/MED-02/maintenance")).Status);
        Assert.Equal(RobotState.Maintenance, (await RobotAsync("MED-02")).State);
        (await oper.PostAsync("/robots/MED-02/maintenance")).IsProblem(409, "ROBOTS_ALREADY_IN_MAINTENANCE");
        (await oper.PostAsync("/robots/MED-02/suspend")).IsProblem(409, "ROBOTS_IN_MAINTENANCE");
        Assert.Equal(200, (await oper.PostAsync("/robots/MED-02/back-to-service")).Status);
        Assert.Equal(RobotState.Available, (await RobotAsync("MED-02")).State);
        (await oper.PostAsync("/robots/MED-02/back-to-service")).IsProblem(409, "ROBOTS_NOT_IN_MAINTENANCE");
        Assert.Equal(["SUSPEND", "ACTIVATE", "MAINTENANCE", "ACTIVATE"], await CommandsAsync("MED-02"));

        // rCharge of engine.js: sending a robot in maintenance to charge takes it out of maintenance first.
        Assert.Equal(200, (await oper.PostAsync("/robots/MED-02/maintenance")).Status);
        Assert.Equal(200, (await oper.PostAsync("/robots/MED-02/charge")).Status);
        Assert.Equal(RobotState.Charging, (await RobotAsync("MED-02")).State);
        var commands = await CommandsAsync("MED-02");
        Assert.Equal(["SUSPEND", "ACTIVATE", "MAINTENANCE", "ACTIVATE", "MAINTENANCE"], commands.Take(5));
        Assert.Equal(["ACTIVATE", "CHARGE"], commands.Skip(5).Order());

        await OpenIncidentAsync("SUP-01");
        (await oper.PostAsync("/robots/SUP-01/suspend"))
            .IsProblem(409, "ROBOTS_OPEN_INCIDENT", "SUP-01 đang có sự cố chưa xử lý. Operator cần xử lý trước khi tạm ngưng.");
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-01").ExecuteUpdateAsync(set => set
            .SetProperty(robot => robot.State, RobotState.Maintenance).SetProperty(robot => robot.IsConnected, false)));
        (await oper.PostAsync("/robots/MED-01/back-to-service")).IsProblem(409, "ROBOTS_OFFLINE", "MED-01 đang mất kết nối");
    }

    [Fact]
    public async Task The_detail_shows_slots_events_and_today_and_the_history_uses_public_codes()
    {
        await oper.PostAsync("/robots/MED-01/maintenance");
        await oper.PostAsync("/robots/MED-01/back-to-service");
        var detail = (await oper.GetAsync("/robots/MED-01")).Body!;
        Assert.Equal(("MED-01", "Xe thuốc", 4, 4), (detail["robot"]!["id"]!.ToString(), detail["typeName"]!.ToString(), (int)detail["typeSlots"]!,
            detail["slotRows"]!.AsArray().Count));
        Assert.Equal(["Đưa về hoạt động", "Gửi bảo trì"], detail["events"]!.AsArray().Take(2).Select(item => item!["act"]!.ToString()));
        Assert.Equal(("MED-01", 0, 0), (detail["events"]![0]!["obj"]!.ToString(), (int)detail["today"]!["done"]!, (int)detail["today"]!["failed"]!));

        var history = await oper.GetAsync("/robots/MED-01/history");
        Assert.Equal(200, history.Status);
        Assert.Empty(history.Body!["trips"]!.AsArray());
        (await oper.GetAsync("/robots/MED-01/history?from=2026-12-02T00:00:00Z&to=2026-12-01T00:00:00Z")).IsProblem(400, "VALIDATION");
    }
}
