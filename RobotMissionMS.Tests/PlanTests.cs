using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Dispatch plan rules of plans.js and engine.js (fallback planner, BR-10 to BR-15).</summary>
[Collection("api")]
public sealed class PlanTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<string> AddAsync(string item = "TH-NORA", string priority = "NORMAL", string department = "F2-ICU", string quantity = "5")
    {
        var created = await oper.PostAsync("/requests", new { department, itemCode = item, quantity, priority });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    private Task RobotAsync(string code, Action<Robot> change) => api.DbAsync(async db =>
    {
        change(await db.Robots.SingleAsync(robot => robot.RobotCode == code));
        await db.SaveChangesAsync();
    });

    private async Task<JsonNode> PlanAsync()
    {
        var created = await oper.PostAsync("/plans");
        Assert.Equal(201, created.Status);
        return created.Body!;
    }

    private static JsonNode Trip(JsonNode plan, string robot) => plan["trips"]!.AsArray().Single(trip => trip!["robotId"]!.ToString() == robot)!;
    private static List<string> Ids(JsonNode? list) => list!.AsArray().Select(item => item!["id"]!.ToString()).ToList();
    private static List<string> Robots(JsonNode plan) => plan["trips"]!.AsArray().Select(trip => trip!["robotId"]!.ToString()).ToList();
    private async Task<List<string>> FeedAsync() => (await oper.GetAsync("/events")).Body!["items"]!.AsArray().Select(line => line!["text"]!.ToString()).ToList();

    [Fact]
    public async Task Fallback_gives_one_mission_per_robot_by_queue_score()
    {
        var normal = await AddAsync();
        var urgent = await AddAsync(priority: "URGENT");
        var high = await AddAsync(priority: "HIGH");
        var supply = await AddAsync(item: "VT-GAC", department: "F2-WARD-A");
        var plan = await PlanAsync();

        Assert.Equal(("FALLBACK", "Lập lại theo yêu cầu Operator", false, 0), (plan["source"]!.ToString(), plan["why"]!.ToString(), (bool)plan["auto"]!, (int)plan["adjust"]!));
        Assert.Equal(["MED-01", "MED-02", "SUP-01"], Robots(plan).Order());
        Assert.Equal([urgent], Ids(Trip(plan, "MED-01")["tasks"]));
        Assert.Equal([high], Ids(Trip(plan, "MED-02")["tasks"]));
        Assert.Equal([supply], Ids(Trip(plan, "SUP-01")["tasks"]));
        Assert.Equal([normal], Ids(plan["waiting"]));
        Assert.Equal(["MED-01", "MED-02"], plan["waiting"]![0]!["targets"]!.AsArray().Select(code => code!.ToString()));
        var trip = Trip(plan, "MED-01");
        Assert.Equal(("Phòng thuốc", 4, 20m, "F2"), (trip["pickupName"]!.ToString(), (int)trip["slots"]!, (decimal)trip["payloadKg"]!, trip["floor"]!.ToString()));
        Assert.Equal(["MED-02"], trip["moveTargets"]!.AsArray().Select(code => code!.ToString()));
        Assert.Equal((3, 60), ((int)plan["tasksCount"]!, (int)plan["stopSeconds"]!));
        Assert.Matches(@"^\d\d:\d\d$", trip["back"]!.ToString());
        Assert.True((double)trip["distance"]! > 0);
    }

    [Fact]
    public async Task BR09_an_urgent_mission_goes_before_an_older_one_with_a_higher_score()
    {
        var old = await AddAsync(priority: "HIGH");
        var urgent = await AddAsync(priority: "URGENT");
        await api.DbAsync(db => db.Missions.Where(mission => mission.MissionCode == old).ExecuteUpdateAsync(set => set
            .SetProperty(mission => mission.CreatedAt, DateTime.UtcNow.AddHours(-2)).SetProperty(mission => mission.DeadlineAt, DateTime.UtcNow.AddMinutes(20))));
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        var queue = (await oper.GetAsync("/tasks/queue")).Body!["items"]!;
        Assert.Equal([urgent, old], Ids(queue));
        Assert.Equal((60, 75), ((int)queue[0]!["score"]!["total"]!, (int)queue[1]!["score"]!["total"]!));
        var plan = await PlanAsync();
        Assert.Equal([urgent], Ids(Trip(plan, "MED-01")["tasks"]));
        Assert.Equal([old], Ids(plan["waiting"]));
    }

    [Fact]
    public async Task BR12_a_robot_takes_no_trip_its_battery_does_not_last_for()
    {
        var code = await AddAsync(department: "F2-PEDS");
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        await PlanAsync();
        var distance = await api.DbAsync(db => db.DispatchPlanTrips.Select(trip => trip.EstimatedDistanceM!.Value).SingleAsync());
        var needed = (int)Math.Ceiling((double)distance * 0.15 + 15 - 0.05);
        Assert.InRange(needed, 30, 60);   // well over the 20 % of the dispatch minimum

        await RobotAsync("MED-01", robot => robot.Battery = needed - 1);
        var plan = await PlanAsync();
        Assert.Empty(plan["trips"]!.AsArray());
        Assert.Equal([code], Ids(plan["waiting"]));
        (await oper.PatchAsync($"/plans/current/tasks/{code}", new { robotId = "MED-01" })).IsProblem(409, "BR-12_BATTERY_SHORT",
            $"MED-01 còn {needed - 1}% pin, chuyến này cần ít nhất {needed}% để giao hết và về tới trạm (BR-12)");

        await RobotAsync("MED-01", robot => robot.Battery = needed);
        Assert.Equal([code], Ids(Trip(await PlanAsync(), "MED-01")["tasks"]));
        await RobotAsync("MED-01", robot => robot.Battery = needed - 1);
        (await oper.PostAsync("/plans/current/release")).IsProblem(409, "PLAN_STALE");
        Assert.Empty(await api.DbAsync(db => db.Trips.ToListAsync()));
    }

    [Fact]
    public async Task Only_ready_robots_get_trips()
    {
        await AddAsync();
        await AddAsync(item: "VT-GAC", department: "F2-WARD-A");
        await RobotAsync("MED-01", robot => robot.IsConnected = false);
        await RobotAsync("MED-02", robot => robot.Battery = 19);
        await RobotAsync("SUP-01", robot => robot.SuspendRequestedAt = DateTime.UtcNow);
        var plan = await PlanAsync();
        Assert.Empty(plan["trips"]!.AsArray());
        Assert.Equal(2, plan["waiting"]!.AsArray().Count);
        Assert.Empty(plan["waiting"]![0]!["targets"]!.AsArray());
        (await oper.PostAsync("/plans/current/release")).IsProblem(409, "PLAN_EMPTY", "Kế hoạch chưa có chuyến nào");
    }

    [Fact]
    public async Task No_plan_without_waiting_missions()
    {
        (await oper.PostAsync("/plans")).IsProblem(409, "NO_PENDING_TASKS", "Không có nhiệm vụ chờ điều phối");
        Assert.Equal(204, (await oper.GetAsync("/plans/current")).Status);
        (await oper.PatchAsync("/plans/current/tasks/NV-9999", new { robotId = "MED-01" })).IsProblem(404, "PLAN_NOT_FOUND", "Chưa có kế hoạch nháp");
        (await oper.PostAsync("/plans/current/release")).IsProblem(404, "PLAN_NOT_FOUND", "Chưa có kế hoạch nháp");
    }

    [Fact]
    public async Task A3_a_mission_moves_between_robots_and_back_to_waiting_by_its_code()
    {
        var first = await AddAsync(priority: "URGENT");
        var second = await AddAsync();
        await PlanAsync();
        var moved = await oper.PatchAsync($"/plans/current/tasks/{second}", new { robotId = "MED-01" });
        Assert.Equal(200, moved.Status);
        Assert.Equal(["MED-01"], Robots(moved.Body!));
        Assert.Equal([first, second], Ids(Trip(moved.Body!, "MED-01")["tasks"]).Order());
        Assert.Equal(1, (int)moved.Body!["adjust"]!);

        var back = await oper.PatchAsync($"/plans/current/tasks/{second}", new { robotId = (string?)null });
        Assert.Equal([second], Ids(back.Body!["waiting"]));
        Assert.Equal(2, (int)back.Body!["adjust"]!);
        var plan = await api.DbAsync(db => db.DispatchPlans.Include(value => value.Tasks).SingleAsync(value => value.Status == DispatchPlanStatus.Draft));
        Assert.Equal("MANUALLY_UNASSIGNED", plan.Tasks.Single(task => task.Status == DispatchPlanTaskStatus.Waiting).WaitReason);
        (await oper.PatchAsync("/plans/current/tasks/NV-9999", new { robotId = "MED-01" })).IsProblem(404, "NOT_FOUND", "Nhiệm vụ không còn");
    }

    [Fact]
    public async Task BR11_a_robot_takes_no_more_missions_than_it_has_slots()
    {
        var codes = new List<string>();
        for (var i = 0; i < 6; i++) codes.Add(await AddAsync());
        var plan = await PlanAsync();
        foreach (var code in Ids(plan["waiting"]).Concat(Ids(Trip(plan, "MED-02")["tasks"])).Take(3))
            Assert.Equal(200, (await oper.PatchAsync($"/plans/current/tasks/{code}", new { robotId = "MED-01" })).Status);
        var full = Ids((await oper.GetAsync("/plans/current")).Body!["waiting"]).First();
        (await oper.PatchAsync($"/plans/current/tasks/{full}", new { robotId = "MED-01" })).IsProblem(409, "BR-11_SLOT_FULL", "MED-01 đã đầy 4 ngăn (BR-11)");
    }

    [Fact]
    public async Task BR10_BR13_a_trip_has_one_pickup_and_one_robot_type()
    {
        await AddAsync(priority: "URGENT");
        var specimen = await AddAsync(item: "XN-MAU", department: "F2-LAB");
        var supply = await AddAsync(item: "VT-GAC", department: "F2-WARD-A");
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        var plan = await PlanAsync();
        Assert.Contains(specimen, Ids(plan["waiting"]));
        const string mixed = "MED-01 đang chở hàng từ điểm lấy khác (BR-10) hoặc sai loại robot (BR-13)";
        (await oper.PatchAsync($"/plans/current/tasks/{specimen}", new { robotId = "MED-01" })).IsProblem(409, "BR-10_PICKUP_MISMATCH", mixed);
        (await oper.PatchAsync($"/plans/current/tasks/{supply}", new { robotId = "MED-01" })).IsProblem(409, "BR-10_PICKUP_MISMATCH", mixed);
    }

    [Fact]
    public async Task BR12_robots_outside_the_draft_or_the_floor_are_refused()
    {
        var code = await AddAsync();
        await PlanAsync();
        (await oper.PatchAsync($"/plans/current/tasks/{code}", new { robotId = "MED-03" })).IsProblem(409, "PLAN_ROBOT_NOT_IN_PLAN", "MED-03 không có trong kế hoạch này");
        (await oper.PatchAsync($"/plans/current/tasks/{code}", new { robotId = "XX-99" })).IsProblem(409, "PLAN_ROBOT_NOT_IN_PLAN", "XX-99 không có trong kế hoạch này");
        var operator2 = await api.LoginAsync("Operator2");
        Assert.Equal(204, (await operator2.GetAsync("/plans/current")).Status);
        (await operator2.PatchAsync($"/plans/current/tasks/{code}", new { robotId = "MED-03" })).IsProblem(404, "PLAN_NOT_FOUND");
    }

    [Fact]
    public async Task Changing_the_priority_in_the_plan_changes_the_mission()
    {
        var code = await AddAsync();
        await PlanAsync();
        var changed = await oper.PatchAsync($"/plans/current/tasks/{code}/priority", new { priority = "URGENT" });
        Assert.Equal(200, changed.Status);
        Assert.Equal(("URGENT", 1), (Trip(changed.Body!, "MED-01")["tasks"]![0]!["priority"]!.ToString(), (int)changed.Body!["adjust"]!));
        Assert.Equal("URGENT", (await oper.GetAsync($"/tasks/{code}")).Text("priority"));
        (await oper.PatchAsync($"/plans/current/tasks/{code}/priority", new { priority = "GAP" })).IsProblem(400, "VALIDATION", "Ưu tiên không hợp lệ");
    }

    [Fact]
    public async Task Dropping_a_trip_or_the_plan_leaves_the_missions_waiting()
    {
        var first = await AddAsync();
        var second = await AddAsync();
        await PlanAsync();
        var dropped = await oper.DeleteAsync("/plans/current/trips/MED-01");
        Assert.Equal(200, dropped.Status);
        Assert.Equal(["MED-02"], Robots(dropped.Body!));
        Assert.Single(Ids(dropped.Body!["waiting"]));
        (await oper.DeleteAsync("/plans/current/trips/MED-01")).IsProblem(404, "NOT_FOUND", "Chuyến này không còn trong kế hoạch");

        Assert.Equal("{\"ok\":true}", (await oper.DeleteAsync("/plans/current")).Body!.ToJsonString());
        Assert.Equal(204, (await oper.GetAsync("/plans/current")).Status);
        Assert.Equal("{\"ok\":true}", (await oper.DeleteAsync("/plans/current")).Body!.ToJsonString());
        foreach (var code in new[] { first, second }) Assert.Equal("PENDING", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
    }

    [Fact]
    public async Task Release_sends_an_order_through_the_outbox()
    {
        var code = await AddAsync();
        await PlanAsync();
        var released = await oper.PostAsync("/plans/current/release");
        Assert.Equal(200, released.Status);
        var batch = released.Body!["batch"]!;
        Assert.Matches("^L-\\d+$", batch["id"]!.ToString());
        Assert.Equal((1, 1, "FALLBACK", "Đang chạy"), ((int)batch["trips"]!, (int)batch["tasks"]!, batch["source"]!.ToString(), batch["result"]!.ToString()));
        Assert.False(string.IsNullOrEmpty(batch["by"]!.ToString()));
        Assert.Equal(204, (await oper.GetAsync("/plans/current")).Status);

        var trip = await api.DbAsync(db => db.Trips.Include(value => value.Robot).SingleAsync());
        Assert.Matches("^CH-\\d+$", trip.TripCode);
        Assert.Equal((TripStatus.Dispatched, TripKind.Delivery, RobotState.OnTrip, "MED-01"), (trip.Status, trip.Kind, trip.Robot.State, trip.Robot.RobotCode));
        var task = (await oper.GetAsync($"/tasks/{code}")).Body!;
        Assert.Equal(("ASSIGNED", 1, "MED-01"), (task["status"]!.ToString(), (int)task["slot"]!, task["robotId"]!.ToString()));

        var outbox = await api.DbAsync(db => db.RobotCommandOutbox.SingleAsync());
        Assert.Equal(("rmms/v1/MED-01/order", RobotCommandOutboxStatus.Pending), (outbox.Topic, outbox.Status));
        var order = JsonNode.Parse(outbox.PayloadJson)!;
        Assert.Equal((trip.TripCode, "MED-01"), (order["orderId"]!.ToString(), order["robotId"]!.ToString()));
        Assert.Equal(["PICKUP", "DELIVER"], order["stops"]!.AsArray().Select(stop => stop!["action"]!.ToString()));
        Assert.Equal(["F2-PHARM", "F2-ICU"], order["stops"]!.AsArray().Select(stop => stop!["nodeId"]!.ToString()));
        var compartment = order["compartments"]![0]!;
        Assert.Equal((1, code, "TH-NORA", 5), ((int)compartment["slot"]!, compartment["taskId"]!.ToString(), compartment["item"]!.ToString(), (int)compartment["qty"]!));
        Assert.True((decimal)compartment["expectedKg"]! > 0);
        Assert.Contains(await FeedAsync(), text => text.StartsWith($"MED-01 nhận chuyến {trip.TripCode}: lấy hàng ở Phòng thuốc, 1 ngăn, giao 1 khoa"));
        Assert.Contains(await FeedAsync(), text => text.StartsWith($"Operator phát lệnh {batch["id"]}: 1 chuyến"));

        var history = (await oper.GetAsync("/plans")).Body!["items"]!.AsArray();
        Assert.Equal(batch["id"]!.ToString(), Assert.Single(history)!["id"]!.ToString());
    }

    [Fact]
    public async Task Release_with_a_robot_no_longer_ready_plans_again()
    {
        await AddAsync();
        await AddAsync();
        await PlanAsync();
        await RobotAsync("MED-01", robot => robot.IsConnected = false);
        var stale = await oper.PostAsync("/plans/current/release");
        stale.IsProblem(409, "PLAN_STALE", "Có robot không còn sẵn sàng. Hệ thống đã lập lại kế hoạch, hãy xem lại trước khi phát lệnh.");
        var plan = stale.Body!["plan"]!;
        Assert.Equal("Lập lại vì robot thay đổi", plan["why"]!.ToString());
        Assert.Equal(["MED-02"], Robots(plan));
        Assert.Empty(await api.DbAsync(db => db.Trips.ToListAsync()));
        Assert.Contains(await FeedAsync(), text => text.StartsWith("MED-01 không còn sẵn sàng khi phát lệnh"));

        await RobotAsync("MED-02", robot => robot.State = RobotState.OnTrip);
        (await oper.PostAsync("/plans/current/release")).IsProblem(409, "PLAN_STALE");
        Assert.Empty(Robots((await oper.GetAsync("/plans/current")).Body!));
        await RobotAsync("MED-02", robot => robot.State = RobotState.Available);
        await PlanAsync();
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        Assert.Equal("MED-02", (await api.DbAsync(db => db.Trips.Include(trip => trip.Robot).SingleAsync())).Robot.RobotCode);
    }

    [Fact]
    public async Task A_plan_made_again_while_the_operator_reads_is_not_released_unseen()
    {
        await AddAsync();
        var seen = (await PlanAsync())["version"]!.ToString();
        await AddAsync(priority: "URGENT");
        var robot = await api.DbAsync(db => db.Robots.SingleAsync(value => value.RobotCode == "MED-02"));
        await api.ServiceAsync<IPlanCommandService, bool>(async service => { await service.AutoDraftAsync(robot.Id); return true; });

        // Both drafts are at number 1: only the plan code tells them apart.
        var fresh = (await oper.GetAsync("/plans/current")).Body!["version"]!.ToString();
        Assert.Equal((".1", ".1"), (seen[^2..], fresh[^2..]));
        Assert.NotEqual(seen, fresh);
        (await oper.SendIfMatchAsync(HttpMethod.Post, "/plans/current/release", seen)).IsProblem(409, "PLAN_CHANGED",
            "Kế hoạch vừa thay đổi sau khi bạn mở. Hãy xem lại bản mới rồi bấm lại.");
        Assert.Empty(await api.DbAsync(db => db.Trips.ToListAsync()));
        Assert.Empty(await api.DbAsync(db => db.RobotCommandOutbox.ToListAsync()));

        Assert.Equal(200, (await oper.SendIfMatchAsync(HttpMethod.Post, "/plans/current/release", fresh)).Status);
    }

    [Fact]
    public async Task Every_change_of_a_plan_gives_it_a_new_version_and_refuses_the_old_one()
    {
        var code = await AddAsync();
        await AddAsync();
        var first = (await PlanAsync())["version"]!.ToString();
        var edited = await oper.SendIfMatchAsync(HttpMethod.Patch, $"/plans/current/tasks/{code}/priority", first, new { priority = "HIGH" });
        Assert.Equal(200, edited.Status);
        var second = edited.Text("version")!;
        Assert.NotEqual(first, second);

        foreach (var old in new[] { first, "L-1.1", "1", "abc" })
        {
            (await oper.SendIfMatchAsync(HttpMethod.Patch, $"/plans/current/tasks/{code}", old, new { robotId = (string?)null })).IsProblem(409, "PLAN_CHANGED");
            (await oper.SendIfMatchAsync(HttpMethod.Patch, $"/plans/current/tasks/{code}/priority", old, new { priority = "URGENT" })).IsProblem(409, "PLAN_CHANGED");
            (await oper.SendIfMatchAsync(HttpMethod.Delete, "/plans/current/trips/MED-01", old)).IsProblem(409, "PLAN_CHANGED");
            (await oper.SendIfMatchAsync(HttpMethod.Delete, "/plans/current", old)).IsProblem(409, "PLAN_CHANGED");
            (await oper.SendIfMatchAsync(HttpMethod.Post, "/plans/current/release", old)).IsProblem(409, "PLAN_CHANGED");
        }
        Assert.Equal(second, (await oper.GetAsync("/plans/current")).Text("version"));

        // The number alone and a request without the header still mean the current draft.
        var moved = await oper.SendIfMatchAsync(HttpMethod.Patch, $"/plans/current/tasks/{code}", second.Split('.')[1], new { robotId = (string?)null });
        Assert.Equal(200, moved.Status);
        Assert.Equal(200, (await oper.DeleteAsync("/plans/current")).Status);
    }

    [Fact]
    public async Task Only_an_operator_changes_plans_and_only_on_their_floor()
    {
        await AddAsync();
        await PlanAsync();
        var supervisor = await api.LoginAsync("Supervisor1");
        Assert.Equal(403, (await supervisor.PostAsync("/plans")).Status);
        Assert.Equal(403, (await supervisor.PostAsync("/plans/current/release")).Status);
        Assert.Equal(403, (await supervisor.DeleteAsync("/plans/current")).Status);
        Assert.Equal(204, (await supervisor.GetAsync("/plans/current")).Status);
        Assert.Equal(["MED-01"], Robots((await supervisor.GetAsync("/plans/current?floor=F2")).Body!));
        var operator2 = await api.LoginAsync("Operator2");
        Assert.Equal("{\"ok\":true}", (await operator2.DeleteAsync("/plans/current")).Body!.ToJsonString());
        Assert.Equal(200, (await oper.GetAsync("/plans/current")).Status);
        Assert.Empty((await operator2.GetAsync("/plans")).Body!["items"]!.AsArray());
    }

    [Fact]
    public async Task BR14_a_free_robot_does_not_replace_a_draft_edited_by_hand()
    {
        var first = await AddAsync();
        await AddAsync();
        await AddAsync();
        await RobotAsync("MED-02", robot => robot.State = RobotState.OnTrip);
        await PlanAsync();
        Assert.Equal(200, (await oper.PatchAsync($"/plans/current/tasks/{first}", new { robotId = (string?)null })).Status);
        var robot = await api.DbAsync(db => db.Robots.SingleAsync(value => value.RobotCode == "MED-02"));
        await RobotAsync("MED-02", value => value.State = RobotState.Available);
        await api.ServiceAsync<IPlanCommandService, bool>(async service => { await service.AutoDraftAsync(robot.Id); return true; });
        var kept = (await oper.GetAsync("/plans/current")).Body!;
        Assert.Equal(("Lập lại theo yêu cầu Operator", 1), (kept["why"]!.ToString(), (int)kept["adjust"]!));
        Assert.Contains(await FeedAsync(), text => text == "MED-02 vừa rảnh nhưng kế hoạch đang có chỉnh tay. Bấm “Lập lại kế hoạch” nếu muốn đưa MED-02 vào.");

        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        await api.ServiceAsync<IPlanCommandService, bool>(async service => { await service.AutoDraftAsync(robot.Id); return true; });
        var drafted = (await oper.GetAsync("/plans/current")).Body!;
        Assert.Equal(("Tự soạn vì MED-02 vừa rảnh", true, 0), (drafted["why"]!.ToString(), (bool)drafted["auto"]!, (int)drafted["adjust"]!));
        Assert.Contains(await FeedAsync(), text => text == "Có kế hoạch mới cho 3 nhiệm vụ đang chờ vì MED-02 vừa rảnh. Mở “Kế hoạch điều phối” để phát lệnh.");
    }

    [Fact]
    public async Task A_new_order_comes_into_an_untouched_draft_by_itself()
    {
        var early = await AddAsync();
        Assert.Equal(204, (await oper.GetAsync("/plans/current")).Status);   // no draft: a new order makes none
        var high = await AddAsync(priority: "HIGH");
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        var before = await PlanAsync();
        Assert.Equal([high], Ids(Trip(before, "MED-01")["tasks"]));

        var urgent = await AddAsync(priority: "URGENT");
        var after = (await oper.GetAsync("/plans/current")).Body!;
        Assert.Equal(("Tự soạn vì có đơn mới vào hàng chờ", true, 0), (after["why"]!.ToString(), (bool)after["auto"]!, (int)after["adjust"]!));
        Assert.Equal([urgent], Ids(Trip(after, "MED-01")["tasks"]));
        Assert.Equal(new[] { early, high }.Order(), Ids(after["waiting"]).Order());
        // The Operator read the plan before the new order came in: it is shown again instead of being released.
        (await oper.SendIfMatchAsync(HttpMethod.Post, "/plans/current/release", before["version"]!.ToString())).IsProblem(409, "PLAN_CHANGED");
        Assert.Equal(200, (await oper.SendIfMatchAsync(HttpMethod.Post, "/plans/current/release", after["version"]!.ToString())).Status);
        Assert.Equal([urgent], await api.DbAsync(db => db.Missions.Where(mission => mission.TripId != null).Select(mission => mission.MissionCode).ToListAsync()));
    }

    [Fact]
    public async Task BR14_a_new_order_leaves_a_draft_edited_by_hand_as_it_is()
    {
        var first = await AddAsync();
        await PlanAsync();
        Assert.Equal(200, (await oper.PatchAsync($"/plans/current/tasks/{first}", new { priority = "HIGH" })).Status);
        var edited = (await oper.GetAsync("/plans/current")).Body!;
        var urgent = await AddAsync(priority: "URGENT");
        var kept = (await oper.GetAsync("/plans/current")).Body!;
        Assert.Equal((edited["version"]!.ToString(), 1), (kept["version"]!.ToString(), (int)kept["adjust"]!));
        Assert.DoesNotContain(urgent, kept.ToJsonString());
        Assert.Contains(urgent, Ids((await oper.GetAsync("/tasks/queue?filter=wait")).Body!["items"]));
        Assert.Contains(urgent, (await PlanAsync()).ToJsonString());
    }

    [Fact]
    public async Task Both_sides_of_the_comparison_carry_the_same_missions_also_after_a_change_by_hand()
    {
        foreach (var department in new[] { "F2-ICU", "F2-PEDS", "F2-WARD-A", "F2-RESP" }) await AddAsync(department: department);
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        var plan = await PlanAsync();
        // The fallback sends one order, so the simple way sends this one too, however many wait.
        Assert.Equal((1, 3), ((int)plan["tasksCount"]!, plan["waiting"]!.AsArray().Count));
        void Same(JsonNode value)
        {
            Assert.Equal(((double)value["distance"]!, (int)value["duration"]!, value["finish"]!.ToString()),
                ((double)value["baseDistance"]!, (int)value["baseDuration"]!, value["baseFinish"]!.ToString()));
            Assert.Equal(value["trips"]!.AsArray().Max(trip => trip!["back"]!.ToString()), value["finish"]!.ToString());
        }
        Same(plan);

        var moved = await oper.PatchAsync($"/plans/current/tasks/{plan["waiting"]![0]!["id"]}", new { robotId = "MED-01" });
        Assert.Equal((200, 2), (moved.Status, (int)moved.Body!["tasksCount"]!));
        var stored = await api.DbAsync(db => db.DispatchPlans.SingleAsync(value => value.Status == DispatchPlanStatus.Draft));
        Assert.True(stored.EstimatedDurationSec <= stored.BaselineDurationSec, $"{stored.EstimatedDurationSec} / {stored.BaselineDurationSec}");
        Assert.True(stored.BaselineDurationSec > (int)plan["baseDuration"]!);
    }

    [Fact]
    public async Task Plan_changes_are_pushed_to_the_floor()
    {
        await AddAsync();
        await using var hub = api.Hub(oper.AccessToken);
        await using var other = api.Hub((await api.LoginAsync("Operator2")).AccessToken);
        var events = new ConcurrentBag<string>();
        hub.On<object>("plan.drafted", _ => events.Add("F2"));
        other.On<object>("plan.drafted", _ => events.Add("F3"));
        await hub.StartAsync();
        await other.StartAsync();
        await hub.InvokeAsync("JoinFloor", "F2");
        await other.InvokeAsync("JoinFloor", "F3");
        await PlanAsync();
        await oper.DeleteAsync("/plans/current");
        await Task.Delay(500);
        Assert.Equal(["F2", "F2"], events.Order());
    }
}
