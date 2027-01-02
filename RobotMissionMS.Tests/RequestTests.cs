using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

[Collection("api")]
public sealed class RequestTests(ApiFixture api)
{
    private static object Form(object? quantity = null, string department = "F2-ICU", string item = "TH-NACL", string? priority = "NORMAL", string deadline = "", string note = "") =>
        new { department, itemCode = item, quantity = quantity ?? "5", priority, deadline, note };

    private static string Quantities(ApiReply reply) => string.Join("+", reply.Body!["parts"]!.AsArray().Select(part => (int)part!["quantity"]!));

    private async Task RejectedAsync(object form, string sentence)
    {
        var oper = await api.LoginAsync("Operator1");
        var preview = await oper.PostAsync("/requests/preview", form);
        Assert.Equal(200, preview.Status);
        Assert.False((bool)preview.Body!["valid"]!);
        Assert.Equal(sentence, preview.Text("error"));
        Assert.Null(preview.Body["parts"]);
        var before = await api.DbAsync(db => db.Missions.CountAsync());
        (await oper.PostAsync("/requests", form)).IsProblem(400, "VALIDATION", sentence);
        Assert.Equal(before, await api.DbAsync(db => db.Missions.CountAsync()));
    }

    [Fact]
    public async Task Specimens_go_only_to_the_laboratory()
    {
        await RejectedAsync(Form("2", department: "F2-WARD-A", item: "XN-MAU"), "Mẫu xét nghiệm chỉ giao tới Phòng xét nghiệm, không giao tới Khoa Nội A (C1)");
        await RejectedAsync(Form("1", department: "F2-ICU", item: "XN-KHIMAU"), "Mẫu xét nghiệm chỉ giao tới Phòng xét nghiệm, không giao tới Hồi sức tích cực (C1)");
        var oper = await api.LoginAsync("Operator1");
        Assert.Equal(201, (await oper.PostAsync("/requests", Form("2", department: "F2-LAB", item: "XN-MAU"))).Status);
        Assert.Equal(201, (await oper.PostAsync("/requests", Form("5", department: "F2-WARD-A", item: "TH-NACL"))).Status);
    }

    [Fact]
    public async Task The_same_form_sent_again_makes_one_order_and_another_one_is_asked_about_first()
    {
        await api.ClearOperationsAsync();
        var oper = await api.LoginAsync("Operator1");
        Task<int> Orders() => api.DbAsync(db => db.Requests.CountAsync());
        var form = Form("20");

        // Three clicks on one form, at the same moment and again later: one order, everybody gets its code.
        var clicks = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => oper.SendKeyedAsync("/requests", "form-1", form)));
        Assert.All(clicks, reply => Assert.Equal(201, reply.Status));
        var code = Assert.Single(clicks.Select(reply => reply.Text("requestCode")).Distinct())!;
        Assert.Equal((201, code), await CodeAsync(oper.SendKeyedAsync("/requests", "form-1", form)));
        Assert.Equal(1, await Orders());

        // Another tab with the same goods is asked about; the Operator may confirm it, and only then there are two.
        var asked = await oper.SendKeyedAsync("/requests", "form-2", form);
        asked.IsProblem(409, "REQUEST_DUPLICATE");
        Assert.Contains(code, asked.Text("detail"));
        Assert.Equal(1, await Orders());
        Assert.Equal(201, (await oper.SendKeyedAsync("/requests", "form-2", new { department = "F2-ICU", itemCode = "TH-NACL", quantity = "20", priority = "NORMAL", confirmDuplicate = true })).Status);
        Assert.Equal(2, await Orders());

        // Other goods, amounts or departments are never asked about, also under a key that was already used.
        Assert.Equal(201, (await oper.SendKeyedAsync("/requests", "form-1", Form("19"))).Status);
        Assert.Equal(201, (await oper.SendKeyedAsync("/requests", "form-3", Form("20", department: "F2-WARD-A"))).Status);
        Assert.Equal(4, await Orders());

        // Three tabs at the same moment: one order, two questions.
        var tabs = await Task.WhenAll(Enumerable.Range(0, 3).Select(tab => oper.SendKeyedAsync("/requests", $"tab-{tab}", Form("7"))));
        Assert.Equal([201, 409, 409], tabs.Select(reply => reply.Status).Order());
        Assert.Equal(5, await Orders());

        // Two minutes later the department may simply need it again.
        await api.DbAsync(db => db.Missions.ExecuteUpdateAsync(set => set.SetProperty(mission => mission.CreatedAt, mission => mission.CreatedAt.AddMinutes(-3))));
        Assert.Equal(201, (await oper.SendKeyedAsync("/requests", "form-4", form)).Status);

        static async Task<(int, string?)> CodeAsync(Task<ApiReply> reply) => ((await reply).Status, (await reply).Text("requestCode"));
    }

    [Fact]
    public async Task Fifty_bottles_are_split_into_six_full_compartments_and_a_rest()
    {
        var oper = await api.LoginAsync("Operator1");
        var preview = await oper.PostAsync("/requests/preview", Form("50", item: " th-nacl ", note: " x "));
        Assert.True((bool)preview.Body!["valid"]!);
        Assert.Equal("8+8+8+8+8+8+2", Quantities(preview));
        Assert.Equal(4.4m, (decimal)preview.Body["parts"]![0]!["weightKg"]!);
        Assert.Equal(1.1m, (decimal)preview.Body["parts"]![6]!["weightKg"]!);
        Assert.Equal(["capPerSlot", "deadline", "deadlineText", "department", "departmentName", "error", "floor", "itemCode", "itemName", "missionType", "note", "parts", "pickupName",
            "priority", "quantity", "requestCode", "row", "typeName", "unit", "valid"], preview.Body.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal(("Phòng thuốc", "x", "50", "TH-NACL"), (preview.Text("pickupName")!, preview.Text("note")!, preview.Text("quantity")!, preview.Text("itemCode")!));

        var created = await oper.PostAsync("/requests", Form("50", note: "x"));
        Assert.Equal(201, created.Status);
        Assert.Matches("^YC-[0-9]+$", created.Text("requestCode"));
        var tasks = created.Body!["tasks"]!.AsArray();
        Assert.Equal([8, 8, 8, 8, 8, 8, 2], tasks.Select(task => (int)task!["quantity"]!));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], tasks.Select(task => (int)task!["part"]!));
        Assert.All(tasks, task => Assert.Equal(7, (int)task!["parts"]!));
        Assert.All(tasks, task => Assert.Matches("^NV-[0-9]+$", task!["id"]!.ToString()));
        Assert.Equal("NaCl 0,9% 500 ml × 8 chai", tasks[0]!["itemText"]!.ToString());
        Assert.Equal("NaCl 0,9% 500 ml × 8 chai · x", tasks[0]!["note"]!.ToString());
        Assert.Equal(("x", "PENDING", "Chờ điều phối", "muted"), (tasks[0]!["userNote"]!.ToString(), tasks[0]!["status"]!.ToString(), tasks[0]!["statusLabel"]!.ToString(), tasks[0]!["statusTone"]!.ToString()));
        Assert.Equal(1.1m, (decimal)tasks[6]!["weightKg"]!);
        var code = tasks[0]!["id"]!.ToString();
        var mission = await api.DbAsync(db => db.Missions.SingleAsync(value => value.MissionCode == code));
        Assert.Null(mission.SlotNo);

        var read = await oper.GetAsync($"/requests/{created.Text("requestCode")}");
        Assert.Equal(7, read.Body!["tasks"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("1", "1"), InlineData("8", "8"), InlineData("9", "8+1"), InlineData(" 10 ", "8+2"), InlineData("10.0", "8+2")]
    public async Task Quantity_accepted(string quantity, string parts) =>
        Assert.Equal(parts, Quantities(await (await api.LoginAsync("Operator1")).PostAsync("/requests/preview", Form(quantity))));

    [Fact]
    public async Task Six_hundred_is_the_limit_of_one_row()
    {
        var oper = await api.LoginAsync("Operator1");
        var preview = await oper.PostAsync("/requests/preview", Form(600));
        Assert.Equal(75, preview.Body!["parts"]!.AsArray().Count);
        await RejectedAsync(Form("601"), "Số lượng tối đa 600 mỗi dòng, tách thành nhiều dòng");
    }

    [Theory]
    [InlineData(""), InlineData("0"), InlineData("-1"), InlineData("1.5"), InlineData("abc"), InlineData("1,5"), InlineData("99999999999999999999999999999999999999")]
    public Task Quantity_rejected(string quantity) => RejectedAsync(Form(quantity), "Số lượng phải là số nguyên lớn hơn 0 (C1)");

    [Fact]
    public async Task Quantity_may_be_missing_or_of_another_type()
    {
        var oper = await api.LoginAsync("Operator1");
        foreach (var form in new object[] { new { department = "F2-ICU", itemCode = "TH-NACL" }, Form(true), Form(new[] { 1 }) })
            Assert.Equal("Số lượng phải là số nguyên lớn hơn 0 (C1)", (await oper.PostAsync("/requests/preview", form)).Text("error"));
    }

    [Fact]
    public async Task Item_and_department_rules()
    {
        await RejectedAsync(Form(item: "MAY-THO"), "“MAY-THO” không có trong danh mục hàng robot chở: không tạo nhiệm vụ, kho cho người vận chuyển (C3)");
        await RejectedAsync(Form(item: " "), "“(trống)” không có trong danh mục hàng robot chở: không tạo nhiệm vụ, kho cho người vận chuyển (C3)");
        await RejectedAsync(Form(department: "F2-WARD-Z"), "Không có khoa “F2-WARD-Z” trên bản đồ (C1)");
        await RejectedAsync(Form(department: ""), "Không có khoa “(trống)” trên bản đồ (C1)");
        await RejectedAsync(Form(department: "F2-PHARM"), "“Phòng thuốc” không phải nơi nhận hàng (C1)");
        await RejectedAsync(Form(priority: "GAP"), "Ưu tiên phải là Thường hoặc Khẩn");
        await RejectedAsync(Form(priority: "HIGH"), "Ưu tiên phải là Thường hoặc Khẩn");
        await RejectedAsync(Form(priority: "URGENT"), "Đơn Khẩn phải ghi ai yêu cầu và lý do ở ô Ghi chú");
        await RejectedAsync(Form(note: new string('a', 501)), "Ghi chú tối đa 500 ký tự");
    }

    [Fact]
    public async Task Department_of_another_floor_is_rejected()
    {
        await RejectedAsync(Form(department: "F3-OBS"), "Khoa Sản thuộc Tầng 3: Operator tầng 3 nhập dòng này");
        var other = await api.LoginAsync("Operator2");
        Assert.Equal("Khoa Nội A thuộc Tầng 2: Operator tầng 2 nhập dòng này",
            (await other.PostAsync("/requests/preview", Form(department: "F2-WARD-A"))).Text("error"));
        Assert.Equal("Tầng F3 chưa có điểm lấy hàng cho “Chở mẫu xét nghiệm” (BR-04)",
            (await other.PostAsync("/requests/preview", Form(department: "F3-OBS", item: "XN-MAU"))).Text("error"));
    }

    [Fact]
    public async Task Inactive_mission_type_is_rejected()
    {
        await SetTypeAsync(false);
        try { await RejectedAsync(Form(), "Loại “Giao thuốc” đang tắt"); }
        finally { await SetTypeAsync(true); }

        Task SetTypeAsync(bool active) => api.DbAsync(db => db.MissionTypes.Where(type => type.Code == "MEDICINE_DELIVERY")
            .ExecuteUpdateAsync(set => set.SetProperty(type => type.IsActive, active)));
    }

    [Fact]
    public async Task Deadline_uses_vietnamese_time()
    {
        var oper = await api.LoginAsync("Operator1");
        api.Clock.SetLocal(10, 0);
        try
        {
            Task<ApiReply> Preview(string deadline) => oper.PostAsync("/requests/preview", Form(deadline: deadline));
            Assert.Equal("Giờ hẹn 09:59 đã qua (C1)", (await Preview("09:59")).Text("error"));
            Assert.Equal("Giờ hẹn 10:00 đã qua (C1)", (await Preview("10:00")).Text("error"));
            Assert.Equal("Giờ hẹn phải có dạng HH:MM", (await Preview("25:00")).Text("error"));
            Assert.Equal("Giờ hẹn phải có dạng HH:MM", (await Preview("10h30")).Text("error"));
            Assert.True((bool)(await Preview("10:30")).Body!["valid"]!);
            var created = await oper.PostAsync("/requests", Form(deadline: "10:30"));
            Assert.Equal("10:30", created.Body!["tasks"]![0]!["deadline"]!.ToString());
            (await oper.PostAsync("/requests", Form(deadline: "09:00"))).IsProblem(400, "VALIDATION", "Giờ hẹn 09:00 đã qua (C1)");
        }
        finally { api.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Create_records_a_lot_and_an_event_of_the_floor()
    {
        await api.ClearOperationsAsync();
        var oper = await api.LoginAsync("Operator1");
        var code = (await oper.PostAsync("/requests", Form("9"))).Text("requestCode");
        var lot = (await oper.GetAsync("/imports")).Body!["items"]!.AsArray().Single()!;
        Assert.Matches("^NH-[0-9]+$", lot["id"]!.ToString());
        Assert.Equal(("Tạo đơn lẻ", "Trần Thị Mai", 1, 1, 0, 2, "COMMITTED"), (lot["fileName"]!.ToString(), lot["by"]!.ToString(), (int)lot["total"]!, (int)lot["accepted"]!,
            (int)lot["rejected"]!, (int)lot["tasks"]!, lot["status"]!.ToString()));
        var line = (await oper.GetAsync("/events")).Body!["items"]!.AsArray().Single()!;
        Assert.Equal($"Operator tạo 2 nhiệm vụ ({code}): NaCl 0,9% 500 ml × 9 chai → Hồi sức tích cực", line["text"]!.ToString());
        Assert.Equal("info", line["kind"]!.ToString());
        Assert.Empty((await (await api.LoginAsync("Operator2")).GetAsync("/imports")).Body!["items"]!.AsArray());
    }

    [Fact]
    public async Task Read_rules()
    {
        var oper = await api.LoginAsync("Operator1");
        var code = (await oper.PostAsync("/requests", Form())).Text("requestCode");
        (await oper.GetAsync("/requests/YC-KHONG-CO")).IsProblem(404, "NOT_FOUND", "Không có yêu cầu này");
        (await (await api.LoginAsync("Operator2")).GetAsync($"/requests/{code}")).IsProblem(403, "FLOOR_FORBIDDEN");
        Assert.Equal(200, (await (await api.LoginAsync("Supervisor1")).GetAsync($"/requests/{code}")).Status);
        var sup = await api.LoginAsync("Supervisor1");
        (await sup.PostAsync("/requests", Form())).IsProblem(403, "FORBIDDEN", "SUPERVISOR không có quyền thực hiện thao tác này (BR-30).");
        (await (await api.AdminAsync()).PostAsync("/requests/preview", Form())).IsProblem(403, "FORBIDDEN");
    }

    [Theory]
    [InlineData("2026-12-29T16:11:00Z", "2026-12-29T17:30:00Z", "00:30 sáng mai")]
    [InlineData("2026-12-29T16:11:00Z", "2026-12-30T01:00:00Z", "08:00 sáng mai")]
    [InlineData("2026-12-29T03:00:00Z", "2026-12-29T10:00:00Z", "17:00")]
    [InlineData("2026-12-29T03:00:00Z", "2026-12-28T10:00:00Z", "28/12 17:00")]
    public void A_deadline_of_another_day_says_so(string now, string deadline, string expected) =>
        Assert.Equal(expected, RobotMissionMS.Business.Common.VietnamTime.Due(DateTimeOffset.Parse(deadline).UtcDateTime, DateTimeOffset.Parse(now).UtcDateTime));

    [Fact]
    public async Task A_morning_deadline_typed_in_the_evening_is_shown_as_tomorrow_before_and_after_the_order()
    {
        await api.ClearOperationsAsync();
        var oper = await api.LoginAsync("Operator1");
        api.Clock.SetLocal(23, 11);
        try
        {
            var form = Form(deadline: "08:00");
            var preview = await oper.PostAsync("/requests/preview", form);
            Assert.Equal(("08:00", "08:00 sáng mai"), (preview.Text("deadline"), preview.Text("deadlineText")));
            Assert.Equal("23:30", (await oper.PostAsync("/requests/preview", Form(deadline: "23:30"))).Text("deadlineText"));
            Assert.Equal(201, (await oper.PostAsync("/requests", form)).Status);
            var queued = Assert.Single((await oper.GetAsync("/tasks/queue")).Body!["items"]!.AsArray())!;
            Assert.Equal(("08:00", "08:00 sáng mai"), (queued["deadline"]!.ToString(), queued["deadlineText"]!.ToString()));
            await api.DispatchAsync();
            var waiting = Assert.Single((await oper.GetAsync("/dispatch")).Body!["waiting"]!.AsArray())!;
            Assert.Equal(("08:00 sáng mai", "APPOINTMENT"), (waiting["deadlineText"]!.ToString(), waiting["reason"]!.ToString()));
        }
        finally { api.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Text_with_a_nul_character_is_stored_without_it()
    {
        var created = await (await api.LoginAsync("Operator1")).PostAsync("/requests", Form(note: "a\0b"));
        Assert.Equal("ab", created.Body!["tasks"]![0]!["userNote"]!.ToString());
    }
}
