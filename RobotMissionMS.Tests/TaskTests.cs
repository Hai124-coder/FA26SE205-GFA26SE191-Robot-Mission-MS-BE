using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

[Collection("api")]
public sealed class TaskTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync()
    {
        api.Clock.Offset = TimeSpan.Zero;
        return Task.CompletedTask;
    }

    private async Task<string> AddAsync(string item = "TH-NORA", string quantity = "5", string priority = "NORMAL", string department = "F2-ICU", ApiClient? client = null)
    {
        var created = await (client ?? oper).PostAsync("/requests", new { department, itemCode = item, quantity, priority, note = priority == "URGENT" ? "BS trực yêu cầu" : null });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    private Task SetAsync(string code, Action<Mission> change) => api.DbAsync(async db =>
    {
        change(await db.Missions.SingleAsync(mission => mission.MissionCode == code));
        await db.SaveChangesAsync();
    });

    private Task<Mission> ReadAsync(string code) => api.DbAsync(db => db.Missions.Include(mission => mission.DeliveryAttempts).SingleAsync(mission => mission.MissionCode == code));
    private async Task<JsonNode> TaskAsync(string code) => (await oper.GetAsync($"/tasks/{code}")).Body!;
    private static object Edit(object? quantity = null, string priority = "NORMAL", string deadline = "", string note = "") => new { quantity = quantity ?? 5, priority, deadline, note };

    private Task FailAsync(string code, bool onboard = false) => SetAsync(code, mission =>
    {
        (mission.Status, mission.FailReason, mission.FailNote, mission.FailCount) = (MissionStatus.DeliveryFailed, MissionFailReason.NoRecipient, "Người nhận vắng", 1);
        mission.OnboardSince = onboard ? DateTime.UtcNow : null;
    });

    [Theory]
    [InlineData("NORMAL", null, 0, 10, 0, 0), InlineData("NORMAL", 121, 2, 10, 0, 0), InlineData("URGENT", 119, 3, 60, 5, 1)]
    [InlineData("NORMAL", 59, 59, 10, 15, 19), InlineData("NORMAL", 29, 60, 10, 25, 20), InlineData("NORMAL", -5, 600, 10, 25, 20)]
    public async Task Score_of_BR07(string priority, int? dueMinutes, int waitedMinutes, int level, int deadline, int wait)
    {
        var code = await AddAsync(priority: priority);
        await SetAsync(code, mission =>
        {
            mission.CreatedAt = DateTime.UtcNow.AddMinutes(-waitedMinutes).AddSeconds(-5);
            mission.DeadlineAt = dueMinutes is { } due ? DateTime.UtcNow.AddMinutes(due).AddSeconds(30) : null;
        });
        Assert.Equal($$"""{"level":{{level}},"deadline":{{deadline}},"wait":{{wait}},"requeue":0,"total":{{level + deadline + wait}}}""", (await TaskAsync(code))["score"]!.ToJsonString());
        await SetAsync(code, mission => mission.Status = MissionStatus.Rescheduled);
        var score = (await TaskAsync(code))["score"]!;
        Assert.Equal((15, level + deadline + wait + 15), ((int)score["requeue"]!, (int)score["total"]!));
    }

    [Fact]
    public async Task Queue_order_filters_and_statistics()
    {
        var normal = await AddAsync();
        var urgent = await AddAsync(priority: "URGENT");
        var old = await AddAsync(item: "VT-GAC");
        var failed = await AddAsync();
        var running = await AddAsync();
        var done = await AddAsync();
        var elsewhere = await AddAsync(department: "F3-OBS", client: await api.LoginAsync("Operator2"));
        await SetAsync(old, mission => mission.CreatedAt = DateTime.UtcNow.AddMinutes(-40));
        await FailAsync(failed);
        await SetAsync(running, mission => { mission.Status = MissionStatus.InProgress; mission.DeadlineAt = DateTime.UtcNow.AddMinutes(-6); });
        await SetAsync(done, mission => mission.Status = MissionStatus.Completed);

        var queue = (await oper.GetAsync("/tasks/queue")).Body!;
        string[] Ids(JsonNode body) => body["items"]!.AsArray().Select(task => task!["id"]!.ToString()).ToArray();
        Assert.Equal([urgent, old, normal, failed, running], Ids(queue));
        Assert.Equal(["all:5", "wait:3", "run:1", "fail:1", "MEDICINE_DELIVERY:4", "SUPPLY_DELIVERY:1", "SPECIMEN_TRANSPORT:0"],
            queue["filters"]!.AsArray().Select(filter => $"{filter!["key"]}:{filter["count"]}"));
        Assert.Equal(["Tất cả", "Chờ điều phối", "Đang thực hiện", "Giao không thành công", "Giao thuốc", "Giao vật tư", "Chở mẫu xét nghiệm"],
            queue["filters"]!.AsArray().Select(filter => filter!["label"]!.ToString()));
        var stats = queue["stats"]!;
        Assert.Equal((3, 1, 1, 1, 3), ((int)stats["waiting"]!, (int)stats["running"]!, (int)stats["overdue"]!, (int)stats["failedOpen"]!, (int)queue["pendingCount"]!));
        Assert.InRange((long)stats["oldestWaitSeconds"]!, 2400, 2460);
        Assert.Equal([old], Ids((await oper.GetAsync("/tasks/queue?filter=SUPPLY_DELIVERY")).Body!));
        Assert.Equal([running], Ids((await oper.GetAsync("/tasks/queue?filter=run")).Body!));
        Assert.Equal("all", (await oper.GetAsync("/tasks/queue?filter=la")).Text("filter"));
        Assert.Contains(elsewhere, Ids((await (await api.LoginAsync("Supervisor1")).GetAsync("/tasks/queue")).Body!));
        Assert.Null((await TaskAsync(running))["score"]);
    }

    [Theory]
    [InlineData(MissionStatus.Pending, "PENDING", "Chờ điều phối", "muted", "EDIT,CANCEL"), InlineData(MissionStatus.Rescheduled, "RESCHEDULED", "Chờ giao lại", "warn", "EDIT,CANCEL")]
    [InlineData(MissionStatus.Assigned, "ASSIGNED", "Đã giao robot", "accent", ""), InlineData(MissionStatus.InProgress, "IN_PROGRESS", "Đang giao", "accent", "")]
    [InlineData(MissionStatus.DeliveryFailed, "DELIVERY_FAILED", "Giao không thành công", "warn", "REDELIVER,CANCEL"), InlineData(MissionStatus.Completed, "COMPLETED", "Hoàn thành", "ok", "")]
    [InlineData(MissionStatus.CompletedByHuman, "COMPLETED_BY_HUMAN", "Người giao tay", "ok", ""), InlineData(MissionStatus.Cancelled, "CANCELLED", "Đã huỷ", "muted", "")]
    public async Task Status_names_keep_the_underscore(MissionStatus status, string name, string label, string tone, string actions)
    {
        var code = await AddAsync();
        await SetAsync(code, mission => { mission.Status = status; mission.FailReason = MissionFailReason.NoRecipient; });
        var task = await TaskAsync(code);
        Assert.Equal((name, label, tone), (task["status"]!.ToString(), task["statusLabel"]!.ToString(), task["statusTone"]!.ToString()));
        Assert.Equal(actions, string.Join(",", task["actions"]!.AsArray().Select(action => action!.ToString())));
        var list = await oper.GetAsync($"/tasks?status={name}");
        Assert.Equal((200, name), (list.Status, list.Body!["items"]!.AsArray().Single()!["status"]!.ToString()));
        (await oper.GetAsync("/tasks?status=INPROGRESS")).IsProblem(400, "VALIDATION");
    }

    [Fact]
    public async Task Task_has_the_mock_shape()
    {
        var task = await TaskAsync(await AddAsync());
        Assert.Equal(["actions", "capPerSlot", "deadline", "deadlineText", "department", "departmentName", "failCount", "failReason", "floor", "id", "itemCode", "itemText", "late", "note",
            "onboard", "part", "parts", "priority", "quantity", "requestCode", "robotId", "score", "slot", "status", "statusLabel", "statusTone", "type", "typeName", "unit",
            "userNote", "waitedSeconds", "weightKg"], task.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
        (await oper.GetAsync("/tasks/NV-KHONG-CO")).IsProblem(404, "NOT_FOUND", "Nhiệm vụ không còn");
        (await (await api.LoginAsync("Operator2")).GetAsync($"/tasks/{task["id"]}")).IsProblem(403, "FLOOR_FORBIDDEN");
    }

    [Fact]
    public async Task Update_rules()
    {
        var code = await AddAsync("TH-NACL");
        var path = $"/tasks/{code}";
        const string quantity = "Số lượng từ 1 đến 8 chai (một ngăn). Cần nhiều hơn thì tạo thêm nhiệm vụ.";
        foreach (var value in new object[] { 0, 9, 1.5, "", "x" }) (await oper.PutAsync(path, Edit(value))).IsProblem(400, "VALIDATION", quantity);
        (await oper.PutAsync(path, new { priority = "NORMAL", quantity = (int?)null })).IsProblem(400, "VALIDATION", quantity);
        (await oper.PutAsync(path, Edit(priority: "GAP"))).IsProblem(400, "VALIDATION", "Ưu tiên không hợp lệ");
        (await oper.PutAsync(path, Edit(deadline: "9h"))).IsProblem(400, "VALIDATION", "Giờ hẹn phải có dạng HH:MM");
        api.Clock.SetLocal(10, 0);
        (await oper.PutAsync(path, Edit(deadline: "09:00"))).IsProblem(400, "VALIDATION", "Giờ hẹn đã qua");
        Assert.False((bool)(await oper.PutAsync(path, Edit())).Body!["changed"]!);

        // URGENT goes before everything else: somebody has to answer for it.
        (await oper.PutAsync(path, Edit(8, "URGENT", "10:30", " "))).IsProblem(400, "VALIDATION", "Đơn Khẩn phải ghi ai yêu cầu và lý do ở ô Ghi chú");
        var changed = await oper.PutAsync(path, Edit(8, "URGENT", "10:30", " gấp "));
        Assert.True((bool)changed.Body!["changed"]!);
        var task = changed.Body["task"]!;
        Assert.Equal((8, 4.4m, "URGENT", "10:30", "gấp", "NaCl 0,9% 500 ml × 8 chai · gấp"), ((int)task["quantity"]!, (decimal)task["weightKg"]!, task["priority"]!.ToString(),
            task["deadline"]!.ToString(), task["userNote"]!.ToString(), task["note"]!.ToString()));
        api.Clock.SetLocal(11, 0);
        Assert.True((bool)(await oper.PutAsync(path, Edit(7, "NORMAL", "10:30"))).Body!["changed"]!);
        Assert.Null((await oper.PutAsync(path, Edit(7, "NORMAL"))).Body!["task"]!["deadline"]);

        api.Clock.Offset = TimeSpan.Zero;
        await SetAsync(code, mission => mission.Status = MissionStatus.Assigned);
        (await oper.PutAsync(path, Edit(1))).IsProblem(409, "TASK_NOT_PENDING", "Nhiệm vụ đã lên robot, không sửa được (C4)");
        (await (await api.LoginAsync("Operator2")).PutAsync(path, Edit(1))).IsProblem(403, "FLOOR_FORBIDDEN");
        (await (await api.LoginAsync("Supervisor1")).PutAsync(path, Edit(1))).IsProblem(403, "FORBIDDEN");
    }

    [Fact]
    public async Task Cancel_rules()
    {
        var code = await AddAsync();
        (await (await api.LoginAsync("Supervisor1")).PostAsync($"/tasks/{code}/cancel", new { reason = "" })).IsProblem(403, "FORBIDDEN");
        (await (await api.LoginAsync("Operator2")).PostAsync($"/tasks/{code}/cancel", new { reason = "" })).IsProblem(403, "FLOOR_FORBIDDEN");
        var reply = await oper.PostAsync($"/tasks/{code}/cancel", new { reason = " " });
        Assert.Equal((200, "CANCELLED"), (reply.Status, reply.Body!["task"]!["status"]!.ToString()));
        Assert.Equal("Không ghi lý do", await api.DbAsync(db => db.MissionStatusHistories.Where(history => history.Mission.MissionCode == code).Select(history => history.Reason).SingleAsync()));
        (await oper.PostAsync($"/tasks/{code}/cancel", new { })).IsProblem(409, "TASK_NOT_CANCELLABLE", "Không huỷ được nhiệm vụ này (C4)");
        (await oper.PostAsync("/tasks/NV-KHONG-CO/cancel", new { })).IsProblem(404, "NOT_FOUND");
        var running = await AddAsync();
        await SetAsync(running, mission => mission.Status = MissionStatus.InProgress);
        (await oper.PostAsync($"/tasks/{running}/cancel", new { })).IsProblem(409, "TASK_NOT_CANCELLABLE");
    }

    [Fact]
    public async Task Failed_delivery_can_be_cancelled_once_the_cargo_is_off_the_robot()
    {
        var code = await AddAsync();
        await FailAsync(code, onboard: true);
        var task = await TaskAsync(code);
        Assert.True((bool)task["onboard"]!);
        Assert.Empty(task["actions"]!.AsArray());
        (await oper.PostAsync($"/tasks/{code}/cancel", new { reason = "x" })).IsProblem(409, "TASK_NOT_CANCELLABLE");
        (await oper.PostAsync($"/tasks/{code}/redeliver")).IsProblem(409, "CARGO_ON_ROBOT", "Hàng còn trên robot, chờ robot mang về điểm lấy");
        await FailAsync(code);
        Assert.Equal("Người nhận vắng", (await TaskAsync(code))["failReason"]!.ToString());
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{code}/cancel", new { reason = "Khoa báo không cần nữa" })).Status);
    }

    [Fact]
    public async Task A_delivery_to_be_made_again_is_taken_by_the_next_robot()
    {
        var failed = await AddAsync();
        await FailAsync(failed);
        await api.DispatchAsync();
        Assert.Equal("DELIVERY_FAILED", (await TaskAsync(failed))["status"]!.ToString());
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{failed}/redeliver")).Status);
        await api.DispatchAsync();
        Assert.Equal("ASSIGNED", (await TaskAsync(failed))["status"]!.ToString());
    }

    [Fact]
    public async Task Redeliver_rules()
    {
        var code = await AddAsync();
        (await oper.PostAsync($"/tasks/{code}/redeliver")).IsProblem(409, "TASK_NOT_FAILED", "Chỉ giao lại được đơn giao không thành công");
        await FailAsync(code);
        (await (await api.LoginAsync("Operator2")).PostAsync($"/tasks/{code}/redeliver")).IsProblem(403, "FLOOR_FORBIDDEN");
        var task = (await oper.PostAsync($"/tasks/{code}/redeliver")).Body!["task"]!;
        Assert.Equal(("RESCHEDULED", "NORMAL", "", 15), (task["status"]!.ToString(), task["priority"]!.ToString(), task["failReason"]!.ToString(), (int)task["score"]!["requeue"]!));
        Assert.Equal($"Operator đưa {code} về hàng chờ để giao lại (RESCHEDULED), đi trước các đơn Thường khác", (await oper.GetAsync("/events")).Body!["items"]![0]!["text"]!.ToString());
        var urgent = await AddAsync(priority: "URGENT");
        await FailAsync(urgent);
        Assert.Equal("URGENT", (await oper.PostAsync($"/tasks/{urgent}/redeliver")).Body!["task"]!["priority"]!.ToString());
    }

    private async Task<Trip> ReleaseAsync()
    {
        await api.DispatchAsync();
        return await api.DbAsync(db => db.Trips.Include(trip => trip.TripStops).Include(trip => trip.Missions).OrderByDescending(trip => trip.CreatedAt).FirstAsync());
    }

    private async Task ApplyAsync(Trip trip, TripExecutionEventType type, int? stop = null, Guid? mission = null) =>
        Assert.True((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service =>
            service.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, DateTimeOffset.UtcNow, stop, mission)))).IsSuccess);

    private async Task FailTripAsync(Trip trip)
    {
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.DeliveryFailed, 2, trip.Missions.Single().Id);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
    }

    // A10: the cargo goes back to the pickup on the RETURN stop added after the last department, then the robot goes home.
    private async Task ReturnAsync(Trip trip)
    {
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 3);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 3);
        await ApplyAsync(trip, TripExecutionEventType.Completed);
    }

    [Fact]
    public async Task A_failed_delivery_can_be_redelivered_after_its_trip_and_released_again()
    {
        var code = await AddAsync();
        var trip = await ReleaseAsync();
        Assert.Equal("ASSIGNED", (await TaskAsync(code))["status"]!.ToString());
        await FailTripAsync(trip);
        var task = await TaskAsync(code);
        Assert.Equal(("DELIVERY_FAILED", true, 1), (task["status"]!.ToString(), (bool)task["onboard"]!, (int)task["failCount"]!));
        Assert.Equal("Người nhận vắng: chờ 0:00 mà cảm biến ngăn 1 vẫn báo còn hàng", task["failReason"]!.ToString());
        Assert.Equal(trip.RobotId, await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == task["robotId"]!.ToString()).Select(robot => robot.Id).SingleAsync()));
        (await oper.PostAsync($"/tasks/{code}/redeliver")).IsProblem(409, "CARGO_ON_ROBOT");

        await ReturnAsync(trip);
        Assert.NotNull((await ReadAsync(code)).ReturnedAt);
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{code}/redeliver")).Status);
        var mission = await ReadAsync(code);
        Assert.Null(mission.TripId);
        Assert.Null(mission.SlotNo);
        var attempt = Assert.Single(mission.DeliveryAttempts);
        Assert.Equal((1, (Guid?)trip.Id, (int?)1, "TIMEOUT"), (attempt.AttemptNo, attempt.TripId, attempt.SlotNo, attempt.ConfirmMode));

        var again = await ReleaseAsync();
        Assert.Equal((again.Id, MissionStatus.Assigned), ((await ReadAsync(code)).TripId, (await ReadAsync(code)).Status));
        await FailTripAsync(again);
        await ReturnAsync(again);
        Assert.Equal(2, (int)(await TaskAsync(code))["failCount"]!);
        var feed = (await oper.GetAsync("/events")).Body!["items"]!.AsArray().Select(line => line!["text"]!.ToString()).ToList();
        Assert.Contains(feed, text => text.Contains($"{code} đã giao không thành công 2 lần"));
        Assert.Contains(feed, text => text.Contains("nhận chuyến"));
        Assert.Contains(feed, text => text.Contains($"đã trả 1 ngăn về Phòng thuốc ({code})"));
    }

    [Fact]
    public async Task A_delivered_mission_leaves_the_robot()
    {
        var code = await AddAsync();
        var trip = await ReleaseAsync();
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        Assert.NotNull((await ReadAsync(code)).OnboardSince);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, 2, trip.Missions.Single().Id);
        Assert.Equal(((DateTime?)null, MissionStatus.Completed), ((await ReadAsync(code)).OnboardSince, (await ReadAsync(code)).Status));
        var feed = (await oper.GetAsync("/events")).Body!["items"]!.AsArray().Select(line => line!["text"]!.ToString()).ToList();
        Assert.Contains(feed, text => text.EndsWith($"đã giao Hồi sức tích cực ({code}): cảm biến ngăn 1 báo ngăn trống"));
        Assert.Contains(feed, text => text.Contains("tới Hồi sức tích cực, mở ngăn 1, chờ khoa lấy hàng (tối đa 3:00)"));
        Assert.Contains(feed, text => text.EndsWith("đã lấy hàng ở Phòng thuốc: 1 ngăn, 0,05 kg"));
    }

    [Fact]
    public async Task What_happens_to_a_waiting_order_shows_in_what_leaves_next()
    {
        await oper.PostAsync("/dispatch/pause");
        var (first, second) = (await AddAsync(), await AddAsync());
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-02").ExecuteUpdateAsync(set => set.SetProperty(robot => robot.IsConnected, false)));
        Task<string> NextAsync() => api.DispatchAsync().ContinueWith(run => run.Result.Trips.SingleOrDefault()?.Missions.Single().Code ?? "");
        Assert.Equal(first, await NextAsync());
        Assert.Equal(200, (await oper.PutAsync($"/tasks/{second}", new { quantity = 5, priority = "URGENT", deadline = "", note = "BS trực yêu cầu" })).Status);
        Assert.Equal(second, await NextAsync());
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{second}/cancel", new { reason = "Khoa không cần nữa" })).Status);
        Assert.Equal(first, await NextAsync());
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{first}/cancel", new { reason = "" })).Status);
        Assert.Equal("", await NextAsync());
    }

    [Fact]
    public async Task Late_tolerates_five_minutes_and_stops_at_the_arrival()
    {
        var code = await AddAsync();
        async Task<bool> Late() => (bool)(await TaskAsync(code))["late"]!;
        await SetAsync(code, mission => mission.DeadlineAt = DateTime.UtcNow.AddSeconds(-290));
        Assert.False(await Late());
        await SetAsync(code, mission => mission.DeadlineAt = DateTime.UtcNow.AddSeconds(-301));
        Assert.True(await Late());
        await FailAsync(code);
        Assert.False(await Late());
        await SetAsync(code, mission => { mission.Status = MissionStatus.Completed; mission.CompletedAt = mission.DeadlineAt!.Value.AddSeconds(30); });
        Assert.False(await Late());
    }

    [Fact]
    public async Task Events_are_filtered_by_floor_and_time()
    {
        var zones = await api.DbAsync(db => db.Zones.ToDictionaryAsync(zone => zone.Code, zone => zone.Id));
        var at = DateTime.UtcNow.AddMinutes(-10);
        await api.DbAsync(async db =>
        {
            ActivityLog Line(string text, string? floor, string? kind, int minute) => new()
                { Action = "X", TargetObject = "X", DisplayText = text, EventKind = kind, ZoneId = floor is null ? null : zones[floor], Timestamp = at.AddMinutes(minute) };
            db.ActivityLogs.AddRange(Line("f2 cũ", "F2", "ok", 0), Line("f2 mới", "F2", "Nhập lô", 2), Line("f3", "F3", "crit", 1), Line("hệ thống", null, "info", 3),
                new ActivityLog { Action = "X", TargetObject = "kỹ thuật", ZoneId = zones["F2"], Timestamp = at.AddMinutes(4) });
            await db.SaveChangesAsync();
        });
        static string[] Texts(ApiReply reply) => reply.Body!["items"]!.AsArray().Select(line => $"{line!["kind"]}:{line["text"]}").ToArray();
        Assert.Equal(["info:f2 mới", "ok:f2 cũ"], Texts(await oper.GetAsync("/events")));
        Assert.Equal(["crit:f3"], Texts(await (await api.LoginAsync("Operator2")).GetAsync("/events")));
        Assert.Equal(["info:f2 mới", "crit:f3", "ok:f2 cũ"], Texts(await (await api.LoginAsync("Supervisor1")).GetAsync("/events")));
        Assert.Equal(["info:f2 mới"], Texts(await oper.GetAsync($"/events?since={Uri.EscapeDataString(at.AddMinutes(1).ToString("O"))}")));
    }
}
