using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.DataAccess.Entities;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>SC-06 and SC-08: saveItem, saveMtype, mtypeToggle and saveCfg of engine.js by public code.</summary>
[Collection("api")]
public sealed class AdminCatalogTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient admin = null!;
    private ApiClient oper = null!;

    private static readonly object Config = new
    {
        stopProd = 60, lowBat = 20, schedWait = 15, timeout = 4, levels = P(10, 60),
        w = P(1, 6), beta = 0.005m, early = 10, late = 5, gather = 0
    };

    // Keys stay upper case: the test client would turn the properties of an anonymous object into camelCase.
    private static Dictionary<string, decimal> P(decimal normal, decimal urgent) => new() { ["NORMAL"] = normal, ["URGENT"] = urgent };

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        admin = await api.AdminAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<JsonObject> ItemAsync(string code)
    {
        var item = (await admin.GetAsync("/items")).Body!["items"]!.AsArray().Single(value => value!["code"]!.ToString() == code)!;
        return new JsonObject
        {
            ["name"] = item["name"]!.ToString(), ["unit"] = item["unit"]!.ToString(), ["pack"] = item["pack"]?.ToString(),
            ["kg"] = (decimal)item["kg"]!, ["capPerSlot"] = (int)item["capPerSlot"]!, ["limitedBy"] = item["limitedBy"]?.ToString()
        };
    }

    private static JsonObject With(JsonObject body, string key, JsonNode? value)
    {
        var copy = body.DeepClone().AsObject();
        copy[key] = value;
        return copy;
    }

    private async Task<JsonNode> TypeAsync(string code) =>
        (await admin.GetAsync("/mission-types")).Body!["items"]!.AsArray().Single(value => value!["code"]!.ToString() == code)!;

    private static object TypeBody(JsonNode type, string? name = null, string? robot = null, object? pickups = null, object? timeout = null) => new
    {
        name = name ?? type["name"]!.ToString(), robotType = robot ?? type["robotType"]!.ToString(), description = type["description"]?.ToString(),
        pickups = pickups ?? type["pickups"], confirmTimeout = timeout ?? type["confirmTimeout"]
    };

    private async Task<string> AddTaskAsync()
    {
        var created = await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    private Task<string?> LastLogAsync(string action) => api.DbAsync(db => db.ActivityLogs.Where(log => log.Action == action)
        .OrderByDescending(log => log.Id).Select(log => log.DisplayText).FirstOrDefaultAsync());

    [Fact]
    public async Task Only_the_administrator_changes_the_catalogue_and_the_rules()
    {
        var nacl = await ItemAsync("TH-NACL");
        foreach (var client in new[] { oper, await api.LoginAsync("Supervisor1") })
        {
            Assert.Equal(403, (await client.PutAsync("/items/TH-NACL", nacl)).Status);
            Assert.Equal(403, (await client.PostAsync("/items", nacl)).Status);
            Assert.Equal(403, (await client.PatchAsync("/items/TH-NACL/status", new { active = false })).Status);
            Assert.Equal(403, (await client.PutAsync("/mission-types/MEDICINE_DELIVERY", new { name = "Giao thuốc" })).Status);
            Assert.Equal(403, (await client.PatchAsync("/mission-types/MEDICINE_DELIVERY/status", new { active = false })).Status);
            Assert.Equal(403, (await client.PutAsync("/config", Config)).Status);
        }
    }

    [Fact]
    public async Task SaveItem_keeps_a_full_slot_within_the_load_of_the_robot_and_suggests_the_largest_quantity()
    {
        var nacl = await ItemAsync("TH-NACL");
        (await admin.PutAsync("/items/TH-NACL", With(nacl, "name", " "))).IsProblem(400, "VALIDATION", "Nhập tên mặt hàng");
        (await admin.PutAsync("/items/TH-NACL", With(nacl, "unit", ""))).IsProblem(400, "VALIDATION", "Nhập đơn vị tính");
        (await admin.PutAsync("/items/TH-NACL", With(nacl, "name", "paracetamol 500 mg"))).IsProblem(409, "ITEMS_DUPLICATE_NAME", "Đã có mặt hàng trùng tên");
        (await admin.PutAsync("/items/TH-NACL", With(nacl, "kg", 31))).IsProblem(400, "VALIDATION", "Khối lượng một đơn vị phải lớn hơn 0 và không quá 30 kg");
        (await admin.PutAsync("/items/TH-NACL", With(nacl, "kg", 0))).IsProblem(400, "VALIDATION", "Khối lượng một đơn vị phải lớn hơn 0 và không quá 30 kg");
        (await admin.PutAsync("/items/TH-NACL", With(nacl, "capPerSlot", 2.5))).IsProblem(400, "ITEMS_CAPACITY_INVALID", "Số lượng tối đa mỗi ngăn là số nguyên từ 1 đến 500");
        (await admin.PutAsync("/items/TH-NACL", With(nacl, "capPerSlot", 10)))
            .IsProblem(400, "ITEMS_OVER_SLOT", "10 chai × 0,55 kg = 5,5 kg, vượt 5 kg mỗi ngăn của Xe thuốc. Giảm tối đa mỗi ngăn xuống 9.");
        (await admin.PutAsync("/items/KHONG-CO", nacl)).IsProblem(404, "ITEMS_NOT_FOUND", "Mặt hàng không còn tồn tại");

        var same = await admin.PutAsync("/items/TH-NACL", nacl);
        Assert.False(same.Body!["changed"]!.GetValue<bool>());
        try
        {
            var saved = await admin.PutAsync("/items/TH-NACL", With(nacl, "capPerSlot", 9));
            Assert.True(saved.Body!["changed"]!.GetValue<bool>());
            Assert.Equal((9, 4.95m, 99), ((int)saved.Body["item"]!["capPerSlot"]!, (decimal)saved.Body["item"]!["fullSlotKg"]!, (int)saved.Body["item"]!["slotLoadPct"]!));
            Assert.DoesNotContain("id", saved.Body["item"]!.AsObject().Select(pair => pair.Key));
            Assert.Equal("TH-NACL · tối đa mỗi ngăn 8 → 9", await LastLogAsync("ITEM_UPDATED"));
            Assert.Equal("Item:TH-NACL", await api.DbAsync(db => db.ActivityLogs.Where(log => log.Action == "ITEM_UPDATED").Select(log => log.TargetObject).FirstAsync()));
        }
        finally { await admin.PutAsync("/items/TH-NACL", nacl); }
    }

    [Fact]
    public async Task A_new_item_is_checked_like_an_edit_and_can_be_turned_off()
    {
        var body = new JsonObject
        {
            ["code"] = "tst-gauze", ["missionType"] = "SUPPLY_DELIVERY", ["name"] = "Gạc thử nghiệm", ["unit"] = "gói", ["pack"] = "Gói 10 miếng",
            ["kg"] = 0.2m, ["capPerSlot"] = 50, ["limitedBy"] = "Thể tích ngăn"
        };
        (await admin.PostAsync("/items", With(body, "code", "x"))).IsProblem(400, "VALIDATION");
        (await admin.PostAsync("/items", With(body, "code", "TH-NACL"))).IsProblem(409, "ITEMS_DUPLICATE_CODE", "Mã mặt hàng đã tồn tại");
        (await admin.PostAsync("/items", With(body, "missionType", "WASTE_COLLECTION"))).IsProblem(400, "VALIDATION", "Chọn loại nhiệm vụ nhập theo lô");
        (await admin.PostAsync("/items", With(body, "kg", 0.5m)))
            .IsProblem(400, "ITEMS_OVER_SLOT", "50 gói × 0,5 kg = 25 kg, vượt 10 kg mỗi ngăn của Xe vật tư. Giảm tối đa mỗi ngăn xuống 20.");
        try
        {
            var created = await admin.PostAsync("/items", body);
            Assert.Equal(201, created.Status);
            Assert.Equal(("TST-GAUZE", "Thể tích ngăn", 100), (created.Body!["item"]!["code"]!.ToString(), created.Body["item"]!["limitedBy"]!.ToString(),
                (int)created.Body["item"]!["slotLoadPct"]!));
            Assert.Equal("TST-GAUZE · Gạc thử nghiệm · Giao vật tư", await LastLogAsync("ITEM_CREATED"));
            Assert.Equal("VOLUME", await api.DbAsync(db => db.Items.Where(item => item.Code == "TST-GAUZE").Select(item => item.CapacityLimitReason).SingleAsync()));

            // F-14: the Operator orders a new item at once; an item that is off can neither be ordered nor imported until it is on again.
            Task<ApiReply> OrderAsync() => oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TST-GAUZE", quantity = "60", priority = "NORMAL" });
            Assert.Equal((201, 2), ((await OrderAsync()).Status, await api.DbAsync(db => db.Missions.CountAsync(mission => mission.Item!.Code == "TST-GAUZE"))));

            var off = await admin.PatchAsync("/items/TST-GAUZE/status", new { active = false });
            Assert.False(off.Body!["active"]!.GetValue<bool>());
            var refused = await OrderAsync();
            Assert.Equal((400, true), (refused.Status, refused.Text("detail").Contains("không có trong danh mục hàng robot chở")));
            Assert.Equal(["TST-GAUZE"], (await admin.GetAsync("/items?active=false")).Body!["items"]!.AsArray().Select(item => item!["code"]!.ToString()));
            Assert.DoesNotContain("TST-GAUZE", (await oper.GetAsync("/items")).Body!["items"]!.AsArray().Select(item => item!["code"]!.ToString()));
            Assert.False((await admin.PatchAsync("/items/TST-GAUZE/status", new { active = false })).Body!["changed"]!.GetValue<bool>());
            (await admin.PatchAsync("/items/TST-GAUZE/status", new { })).IsProblem(400, "VALIDATION");
            Assert.True((await admin.PatchAsync("/items/TST-GAUZE/status", new { active = true })).Body!["active"]!.GetValue<bool>());
            Assert.Empty((await admin.GetAsync("/items?active=false")).Body!["items"]!.AsArray());
            Assert.Contains("TST-GAUZE", (await oper.GetAsync("/items")).Body!["items"]!.AsArray().Select(item => item!["code"]!.ToString()));
        }
        finally
        {
            await api.ClearOperationsAsync();
            await api.DbAsync(db => db.Items.Where(item => item.Code == "TST-GAUZE").ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task SaveMtype_follows_the_engine_rules_and_reports_where_each_floor_picks_up()
    {
        var medicine = await TypeAsync("MEDICINE_DELIVERY");
        Assert.Equal(("PHARMACY", "F2-PHARM"), (medicine["pickupKind"]!.ToString(), medicine["pickupOf"]!["F2"]!["code"]!.ToString()));
        Assert.Equal("F2-PHARM", medicine["pickups"]!["F2"]!.ToString());
        var waste = await TypeAsync("WASTE_COLLECTION");
        Assert.Null(waste["pickupOf"]!["F2"]);

        (await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine, name: " "))).IsProblem(400, "VALIDATION", "Nhập tên loại nhiệm vụ");
        (await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine, name: "giao vật tư")))
            .IsProblem(409, "MISSION_TYPES_DUPLICATE_NAME", "Đã có loại nhiệm vụ trùng tên");
        (await admin.PutAsync("/mission-types/WASTE_COLLECTION", TypeBody(waste, robot: "MED_CART"))).IsProblem(400, "VALIDATION", "Chọn loại robot thực hiện");
        (await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine, pickups: new Dictionary<string, string> { ["F2"] = "F3-PHARM" })))
            .IsProblem(400, "MISSION_TYPES_PICKUP_LOCATION_NOT_FOUND", "Điểm lấy phải nằm trên đúng tầng");
        (await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine, timeout: 20)))
            .IsProblem(400, "VALIDATION", "Thời gian chờ khoa lấy hàng phải từ 30 đến 1800 giây");
        (await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine, robot: "WASTE_CART")))
            .IsProblem(400, "MISSION_TYPES_ROBOT_NO_SLOTS", "Xe gom rác không có ngăn chứa hàng");
        (await admin.PutAsync("/mission-types/SUPPLY_DELIVERY", TypeBody(await TypeAsync("SUPPLY_DELIVERY"), robot: "MED_CART")))
            .IsProblem(409, "MISSION_TYPES_ITEM_OVER_SLOT");
        (await admin.PutAsync("/mission-types/NONE", TypeBody(medicine))).IsProblem(404, "MISSION_TYPES_NOT_FOUND", "Loại nhiệm vụ không còn tồn tại");

        Assert.False((await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine))).Body!["changed"]!.GetValue<bool>());
        try
        {
            var saved = await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine, timeout: 200));
            Assert.True(saved.Body!["changed"]!.GetValue<bool>());
            Assert.Equal(("F2-PHARM", 200), (saved.Body["missionType"]!["pickups"]!["F2"]!.ToString(), (int)saved.Body["missionType"]!["confirmTimeout"]!));
            Assert.Equal("Giao thuốc · thời gian chờ 180 → 200 s", await LastLogAsync("MISSION_TYPE_UPDATED"));

            await AddTaskAsync();
            Assert.Equal(1, (int)(await TypeAsync("MEDICINE_DELIVERY"))["today"]!);
            (await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine, robot: "SUPPLY_CART", timeout: 200)))
                .IsProblem(409, "MISSION_TYPES_ACTIVE_WORK_EXISTS", "Đang có 1 nhiệm vụ chưa xong, chưa đổi được loại robot thực hiện");
        }
        finally { await admin.PutAsync("/mission-types/MEDICINE_DELIVERY", TypeBody(medicine)); }
    }

    [Fact]
    public async Task MtypeToggle_refuses_while_tasks_are_open_and_stops_the_schedules()
    {
        await AddTaskAsync();
        (await admin.PatchAsync("/mission-types/MEDICINE_DELIVERY/status", new { active = false }))
            .IsProblem(409, "MISSION_TYPES_ACTIVE_WORK_EXISTS", "Chưa tắt được “Giao thuốc”: còn 1 nhiệm vụ chưa xong");

        await api.DbAsync(async db =>
        {
            db.MissionSchedules.Add(new MissionSchedule
            {
                Id = Guid.NewGuid(), Name = "Gom rác thử", MissionTypeId = await db.MissionTypes.Where(type => type.Code == "WASTE_COLLECTION").Select(type => type.Id).SingleAsync(),
                ZoneId = await db.Zones.Where(zone => zone.Code == "F2").Select(zone => zone.Id).SingleAsync(), DaysOfWeek = [1, 2, 3, 4, 5, 6, 7],
                RunTime = new TimeOnly(23, 50), IsActive = true, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        });
        try
        {
            var off = await admin.PatchAsync("/mission-types/WASTE_COLLECTION/status", new { active = false });
            Assert.True(off.Body!["changed"]!.GetValue<bool>());
            Assert.Equal((false, 1), (off.Body["missionType"]!["enabled"]!.GetValue<bool>(), (int)off.Body["schedules"]!));
            Assert.Equal("Gom rác · 1 lịch định kỳ sẽ không chạy", await LastLogAsync("MISSION_TYPE_DISABLED"));
            Assert.False((await admin.PatchAsync("/mission-types/WASTE_COLLECTION/status", new { active = false })).Body!["changed"]!.GetValue<bool>());
        }
        finally { await admin.PatchAsync("/mission-types/WASTE_COLLECTION/status", new { active = true }); }
        Assert.Equal("Gom rác", await LastLogAsync("MISSION_TYPE_ENABLED"));
    }

    [Fact]
    public async Task SaveCfg_checks_every_value_and_takes_effect_at_once()
    {
        object With(object? stopProd = null, object? lowBat = null, object? timeout = null, object? levels = null, object? w = null, object? beta = null, object? early = null, object? late = null) => new
        {
            stopProd = stopProd ?? 60, lowBat = lowBat ?? 20, schedWait = 15, timeout = timeout ?? 4,
            levels = levels ?? P(10, 60), w = w ?? P(1, 6), beta = beta ?? 0.005m, early = early ?? 10, late = late ?? 5, gather = 0
        };
        (await admin.PutAsync("/config", With(stopProd: 3))).IsProblem(400, "CONFIG_INVALID_REQUEST", "Thời gian dừng khi vận hành phải là số nguyên từ 5 đến 600");
        (await admin.PutAsync("/config", With(lowBat: 20.5))).IsProblem(400, "CONFIG_INVALID_REQUEST", "Ngưỡng pin thấp phải là số nguyên từ 5 đến 60");
        (await admin.PutAsync("/config", With(timeout: 1))).IsProblem(400, "CONFIG_INVALID_REQUEST", "Thời gian mất kết nối phải là số nguyên từ 2 đến 120");
        (await admin.PutAsync("/config", With(levels: P(10, 300))))
            .IsProblem(400, "CONFIG_INVALID_REQUEST", "Điểm mức ưu tiên phải là số nguyên từ 0 đến 200");
        (await admin.PutAsync("/config", With(levels: P(30, 30)))).IsProblem(400, "CONFIG_INVALID_REQUEST", "Điểm phải tăng dần: Thường < Khẩn");
        (await admin.PutAsync("/config", With(w: P(0, 6)))).IsProblem(400, "CONFIG_INVALID_REQUEST", "Trọng số AI phải là số nguyên từ 1 đến 50");
        (await admin.PutAsync("/config", With(w: P(4, 3)))).IsProblem(400, "CONFIG_INVALID_REQUEST", "Trọng số AI phải không giảm: Thường ≤ Khẩn");
        (await admin.PutAsync("/config", With(beta: 2))).IsProblem(400, "CONFIG_INVALID_REQUEST", "β phải từ 0 đến 1");
        (await admin.PutAsync("/config", With(early: 61))).IsProblem(400, "CONFIG_INVALID_REQUEST", "Số phút tới sớm nhất trước giờ hẹn phải là số nguyên từ 0 đến 60");
        Assert.False((await admin.PutAsync("/config", Config)).Body!["changed"]!.GetValue<bool>());

        var catalog = api.Services.GetRequiredService<RobotLiveCatalog>();
        catalog.Stale = false;
        try
        {
            var saved = await admin.PutAsync("/config", With(lowBat: 25, timeout: 7, w: P(1, 8), beta: 0.01m, early: 12, late: 3));
            Assert.True(saved.Body!["changed"]!.GetValue<bool>());
            Assert.Equal((25, 7, 8m, 0.01m), ((int)saved.Body["config"]!["lowBat"]!, (int)saved.Body["config"]!["timeout"]!,
                (decimal)saved.Body["config"]!["w"]!["URGENT"]!, (decimal)saved.Body["config"]!["beta"]!));
            Assert.Equal("pin thấp 20 → 25; mất kết nối 4 → 7; trọng số AI Khẩn 6 → 8; β 0.005 → 0.01; tới sớm nhất trước giờ hẹn (phút) 10 → 12; tới trễ nhất sau giờ hẹn (phút) 5 → 3", await LastLogAsync("SYSTEM_CONFIGURATION_UPDATED"));
            Assert.True(catalog.Stale);
            Assert.Equal("25", await api.DbAsync(db => db.SystemSettings.Where(setting => setting.Key == "Battery.MinDispatchPercent").Select(setting => setting.Value).SingleAsync()));

            AiPlanConfig? sent = null;
            (api.Ai.Enabled, api.Ai.Answer) = (true, request => { sent = request.Config; return null; });
            await AddTaskAsync();
            await api.DispatchAsync();
            Assert.Equal((25d, 0.01, 8d, 180d), (sent!.MinBattery, sent.Beta, sent.PriorityWeight["URGENT"], sent.GraceSeconds));
        }
        finally
        {
            api.Ai.Reset();
            await admin.PutAsync("/config", Config);
        }
        Assert.Equal("""{"NORMAL":1,"URGENT":6}""", (await oper.GetAsync("/config")).Body!["w"]!.ToJsonString());
    }
}
