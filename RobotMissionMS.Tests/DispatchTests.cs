using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>
/// Continuous dispatch with the fallback planner (BR-09 to BR-15, BR-52): robots take their next trip by themselves, the Operator steps in when needed.
/// api.DispatchAsync() is one look of the dispatch worker.
/// </summary>
[Collection("api")]
public sealed class DispatchTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public async Task DisposeAsync()
    {
        api.Clock.Offset = TimeSpan.Zero;
        await api.SettingAsync("Scheduler.GatherSeconds", "0");
    }

    private async Task<string> AddAsync(string item = "TH-NORA", string priority = "NORMAL", string department = "F2-ICU", string? deadline = null)
    {
        var created = await oper.PostAsync("/requests", new { department, itemCode = item, quantity = "5", priority, deadline, note = priority == "URGENT" ? "BS trực yêu cầu" : null });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    private Task RobotAsync(string code, Action<Robot> change) => api.DbAsync(async db =>
    {
        change(await db.Robots.SingleAsync(robot => robot.RobotCode == code));
        await db.SaveChangesAsync();
    });

    /// <summary>The floor is paused, so what was chosen stays on the screen.</summary>
    private async Task<JsonNode> ChosenAsync()
    {
        await oper.PostAsync("/dispatch/pause");
        await api.DispatchAsync();
        return await BoardAsync();
    }

    private async Task<JsonNode> BoardAsync() => (await oper.GetAsync("/dispatch")).Body!;
    private static JsonNode Next(JsonNode board, string robot) => board["next"]!.AsArray().Single(trip => trip!["robotId"]!.ToString() == robot)!;
    private static List<string> Ids(JsonNode? list) => list!.AsArray().Select(item => item!["id"]!.ToString()).ToList();
    private static List<string> Robots(JsonNode board) => board["next"]!.AsArray().Select(trip => trip!["robotId"]!.ToString()).ToList();
    private static JsonNode Waiting(JsonNode board, string code) => board["waiting"]!.AsArray().Single(task => task!["id"]!.ToString() == code)!;
    private async Task<List<string>> FeedAsync() => (await oper.GetAsync("/events")).Body!["items"]!.AsArray().Select(line => line!["text"]!.ToString()).ToList();
    private Task<List<string>> OnTripAsync() => api.DbAsync(db => db.Trips.OrderBy(trip => trip.CreatedAt).Select(trip => trip.Robot.RobotCode).ToListAsync());
    private async Task<(string Status, string? Robot)> TaskAsync(string code) { var task = await oper.GetAsync($"/tasks/{code}"); return (task.Text("status")!, task.Text("robotId")); }
    private Task<ApiReply> SendAsync(string robot, params string[] taskIds) => oper.PostAsync($"/dispatch/robots/{robot}/go", new { taskIds });

    private async Task ApplyAsync(Trip trip, TripExecutionEventType type, int? stop = null) => Assert.True((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service =>
        service.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, DateTimeOffset.UtcNow + api.Clock.Offset, stop)))).IsSuccess, type.ToString());

    /// <summary>The robot of the last trip has delivered everything and drives home.</summary>
    private async Task<Trip> DeliveredAsync()
    {
        var trip = await api.DbAsync(db => db.Trips.Include(value => value.TripStops).OrderByDescending(value => value.CreatedAt).FirstAsync());
        foreach (var stop in trip.TripStops.OrderBy(stop => stop.Seq))
        {
            await ApplyAsync(trip, TripExecutionEventType.Arrived, stop.Seq);
            if (stop.Action == TripStopAction.Pickup) await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, stop.Seq);
            else foreach (var mission in await api.DbAsync(db => db.Missions.Where(mission => mission.TripId == trip.Id && mission.ToLocationId == stop.LocationId).Select(mission => mission.Id).ToListAsync()))
                Assert.True((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service => service.ApplyAsync(
                    new TripExecutionEvent(trip.Id, trip.RobotId, TripExecutionEventType.CompartmentEmpty, DateTimeOffset.UtcNow + api.Clock.Offset, stop.Seq, mission)))).IsSuccess);
            await ApplyAsync(trip, TripExecutionEventType.StopCompleted, stop.Seq);
        }
        return trip;
    }

    [Fact]
    public async Task The_board_tells_who_can_work_when_nothing_waits_too()
    {
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        await RobotAsync("SUP-01", robot => robot.State = RobotState.Charging);
        await api.DispatchAsync();
        Assert.Equal(["MED-01 READY", "MED-02 OFF", "SUP-01 SOON"], (await BoardAsync())["robots"]!.AsArray().Select(robot => $"{robot!["id"]} {robot["state"]}").Order());
    }

    [Fact]
    public async Task A_free_robot_takes_a_new_order_and_leaves_by_itself()
    {
        var code = await AddAsync();
        Assert.Equal(("NEW", 0), (Waiting(await BoardAsync(), code)["reason"]!.ToString(), (await BoardAsync())["next"]!.AsArray().Count));
        await api.DispatchAsync();

        Assert.Equal(("ASSIGNED", "MED-01"), await TaskAsync(code));
        var (trip, plan) = await api.DbAsync(async db => (await db.Trips.Include(value => value.Robot).SingleAsync(), await db.DispatchPlans.Include(value => value.Tasks).SingleAsync()));
        Assert.Equal((TripStatus.Dispatched, RobotState.OnTrip, null, plan.Id), (trip.Status, trip.Robot.State, trip.DispatchedByUserId, trip.PlanId));
        Assert.Equal((DispatchPlanStatus.Released, DispatchPlanSource.Fallback, null, 0, 1), (plan.Status, plan.Source, plan.ReleasedByUserId, plan.ManualEditCount, plan.Tasks.Count));
        Assert.Contains($"MED-01 nhận chuyến {trip.TripCode}: lấy hàng ở Phòng thuốc, 1 ngăn, giao 1 khoa (xếp dự phòng)", await FeedAsync());
        var batch = (await oper.GetAsync("/plans")).Body!["items"]![0]!;
        Assert.Equal(("", 1, "Đang chạy", "MED-01"), (batch["by"]!.ToString(), (int)batch["tasks"]!, batch["result"]!.ToString(), batch["robots"]![0]!.ToString()));

        // The order of contracts/mqtt.md goes through the outbox.
        var command = await api.DbAsync(db => db.RobotCommandOutbox.SingleAsync());
        Assert.Equal(("DISPATCH_TRIP", "rmms/v1/MED-01/order", RobotCommandOutboxStatus.Pending, plan.Id), (command.CommandType, command.Topic, command.Status, command.PlanId));
        var order = JsonNode.Parse(command.PayloadJson)!;
        Assert.Equal((trip.TripCode, "MED-01", command.Id.ToString()), (order["orderId"]!.ToString(), order["robotId"]!.ToString(), order["commandId"]!.ToString()));
        Assert.Equal(["PICKUP", "DELIVER"], order["stops"]!.AsArray().Select(stop => stop!["action"]!.ToString()));
        Assert.Equal((1, code, "TH-NORA", 5), ((int)order["compartments"]![0]!["slot"]!, order["compartments"]![0]!["taskId"]!.ToString(), order["compartments"]![0]!["item"]!.ToString(),
            (int)order["compartments"]![0]!["qty"]!));
        Assert.Empty((await BoardAsync())["waiting"]!.AsArray());
    }

    [Theory]
    [InlineData(44, 23.3)] // in the long corridor, between two doors
    [InlineData(66, 10.2)] // in the short corridor at the back
    [InlineData(36, 24.5)] // on the threshold of a ward
    public async Task A_robot_brought_back_into_service_in_a_corridor_starts_from_there(double x, double y)
    {
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        await RobotAsync("MED-01", robot => (robot.CurrentX, robot.CurrentY) = (x, y));
        await AddAsync();
        await api.DispatchAsync();

        var order = JsonNode.Parse((await api.DbAsync(db => db.RobotCommandOutbox.SingleAsync(command => command.CommandType == "DISPATCH_TRIP"))).PayloadJson)!;
        var first = order["path"]![0]!;
        // Not its home, which is behind the walls of the pharmacy: an end of the section it stands on, in a straight line along that section.
        Assert.NotEqual("F2-CS-PH", first["nodeId"]!.ToString());
        var (dx, dy) = (Math.Abs((double)first["x"]! - x), Math.Abs((double)first["y"]! - y));
        Assert.True(Math.Min(dx, dy) <= 0.5 && Math.Max(dx, dy) < 16, $"{first} from {x}, {y}");
        Assert.Equal("F2-CS-PH", order["returnPath"]!.AsArray()[^1]!["nodeId"]!.ToString());
    }

    [Fact]
    public async Task Fallback_gives_one_mission_per_robot_by_queue_score()
    {
        var older = await AddAsync();
        var urgent = await AddAsync(priority: "URGENT");
        var supply = await AddAsync(item: "VT-GAC", department: "F2-WARD-A");
        var newer = await AddAsync();
        await api.DbAsync(db => db.Missions.Where(mission => mission.MissionCode == older).ExecuteUpdateAsync(set => set.SetProperty(mission => mission.CreatedAt, DateTime.UtcNow.AddMinutes(-20))));
        var board = await ChosenAsync();

        Assert.Equal(("FALLBACK", true), (board["source"]!.ToString(), (bool)board["paused"]!));
        Assert.Equal(["MED-01", "MED-02", "SUP-01"], Robots(board).Order());
        Assert.Equal([urgent], Ids(Next(board, "MED-01")["tasks"]));
        Assert.Equal([older], Ids(Next(board, "MED-02")["tasks"]));
        Assert.Equal([supply], Ids(Next(board, "SUP-01")["tasks"]));
        Assert.Equal([newer], Ids(board["waiting"]));
        var wait = board["waiting"]![0]!;
        Assert.Equal(("BUSY", "MED-01,MED-02"), (wait["reason"]!.ToString(), string.Join(',', wait["targets"]!.AsArray().Select(code => code!.ToString()))));
        Assert.Matches(@"^\d\d:\d\d$", wait["eta"]!.ToString());
        var trip = Next(board, "MED-01");
        Assert.Equal(("Phòng thuốc", 4, 20m, true), (trip["pickupName"]!.ToString(), (int)trip["slots"]!, (decimal)trip["payloadKg"]!, (bool)trip["ready"]!));
        Assert.True((double)trip["distance"]! > 0);
        Assert.Empty(await OnTripAsync());
    }

    [Fact]
    public async Task BR09_an_urgent_mission_goes_before_an_older_one_with_a_higher_score()
    {
        var old = await AddAsync();
        var urgent = await AddAsync(priority: "URGENT");
        await api.DbAsync(db => db.Missions.Where(mission => mission.MissionCode == old).ExecuteUpdateAsync(set => set
            .SetProperty(mission => mission.CreatedAt, DateTime.UtcNow.AddHours(-2)).SetProperty(mission => mission.DeadlineAt, DateTime.UtcNow.AddMinutes(8))));
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        var board = await ChosenAsync();
        Assert.Equal([urgent], Ids(Next(board, "MED-01")["tasks"]));
        Assert.Equal([old], Ids(board["waiting"]));
    }

    [Fact]
    public async Task BR12_a_robot_takes_no_trip_its_battery_does_not_last_for()
    {
        var code = await AddAsync(department: "F2-PEDS");
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        var distance = (double)Next(await ChosenAsync(), "MED-01")["distance"]!;
        var needed = (int)Math.Ceiling(distance * 0.15 + 15 - 0.05);
        Assert.InRange(needed, 30, 60);   // well over the 20 % of the dispatch minimum

        await RobotAsync("MED-01", robot => robot.Battery = needed - 2);
        (await SendAsync("MED-01", code)).IsProblem(409, "ROBOTS_NOT_READY");   // the battery went down since the choice
        await api.DispatchAsync();
        var board = await BoardAsync();
        Assert.Empty(Robots(board));
        Assert.Equal("BUSY", Waiting(board, code)["reason"]!.ToString());

        await RobotAsync("MED-01", robot => robot.Battery = needed + 1);
        await api.DispatchAsync();
        Assert.Equal(200, (await SendAsync("MED-01", code)).Status);
    }

    [Fact]
    public async Task Only_robots_that_can_work_are_chosen()
    {
        var (medicine, supply) = (await AddAsync(), await AddAsync(item: "VT-GAC", department: "F2-WARD-A"));
        await RobotAsync("MED-01", robot => robot.IsConnected = false);
        await RobotAsync("MED-02", robot => robot.Battery = 19);
        await RobotAsync("SUP-01", robot => robot.SuspendRequestedAt = DateTime.UtcNow);
        await api.DispatchAsync();
        var board = await BoardAsync();
        Assert.Empty(Robots(board));
        Assert.All(new[] { medicine, supply }, code => Assert.Equal("NO_ROBOT", Waiting(board, code)["reason"]!.ToString()));
        Assert.Null(Waiting(board, medicine)["eta"]);
        Assert.Empty(Waiting(board, medicine)["targets"]!.AsArray());
        Assert.All(board["robots"]!.AsArray(), robot => Assert.Equal("OFF", robot!["state"]!.ToString()));
        Assert.Empty(await OnTripAsync());
    }

    [Fact]
    public async Task On_a_paused_floor_robots_wait_until_the_operator_sends_them()
    {
        var code = await AddAsync();
        var paused = await oper.PostAsync("/dispatch/pause");
        Assert.Equal((200, true), (paused.Status, (bool)paused.Body!["paused"]!));
        Assert.False(string.IsNullOrEmpty(paused.Text("pausedBy")));
        await api.DispatchAsync();
        Assert.Empty(await OnTripAsync());

        // Another order comes in: what the Operator had read is not what would leave now.
        await api.DispatchAsync();
        (await SendAsync("MED-01", code, "NV-9999")).IsProblem(409, "DISPATCH_CHANGED", "Danh sách đơn của robot vừa thay đổi. Xem lại rồi bấm lại.");
        (await SendAsync("SUP-01", code)).IsProblem(409, "DISPATCH_CHANGED");
        (await SendAsync("MED-03", code)).IsProblem(409, "DISPATCH_CHANGED");
        Assert.Equal(200, (await SendAsync("MED-01", code)).Status);

        var trip = await api.DbAsync(db => db.Trips.Include(value => value.DispatchedByUser).SingleAsync());
        Assert.Equal("Operator1", trip.DispatchedByUser!.Username);
        Assert.Contains(await FeedAsync(), text => text.EndsWith("giao 1 khoa (Operator cho đi)", StringComparison.Ordinal));
        Assert.NotEqual("", (await oper.GetAsync("/plans")).Body!["items"]![0]!["by"]!.ToString());
        (await SendAsync("MED-01", code)).IsProblem(409, "ROBOTS_NOT_READY");   // pressed twice

        var second = await AddAsync();
        await api.DispatchAsync();
        Assert.Single(await OnTripAsync());
        Assert.False((bool)(await oper.PostAsync("/dispatch/resume")).Body!["paused"]!);
        await api.DispatchAsync();
        Assert.Equal(("ASSIGNED", "MED-02"), await TaskAsync(second));
        Assert.Equal(["Operator bật lại tự động: robot sẵn sàng thì tự đi", "Operator tạm dừng tự động: robot về trạm thì chờ Operator cho đi"], (await FeedAsync()).Where(text => text.Contains("tự động")));
    }

    [Fact]
    public async Task A_robot_on_its_way_home_has_its_next_trip_and_an_urgent_order_still_takes_the_place()
    {
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        await AddAsync();
        await api.DispatchAsync();
        var next = await AddAsync(department: "F2-WARD-A");
        await api.DispatchAsync();
        // It still delivers: nothing is chosen for it yet.
        var board = await BoardAsync();
        Assert.Empty(Robots(board));
        Assert.Equal(("BUSY", "MED-01"), (Waiting(board, next)["reason"]!.ToString(), Waiting(board, next)["robotId"]!.ToString()));

        var trip = await DeliveredAsync();
        await api.DispatchAsync();
        board = await BoardAsync();
        Assert.Equal((false, next), ((bool)Next(board, "MED-01")["ready"]!, Ids(Next(board, "MED-01")["tasks"]).Single()));
        Assert.Equal("SOON", board["robots"]!.AsArray().Single(robot => robot!["id"]!.ToString() == "MED-01")!["state"]!.ToString());
        (await SendAsync("MED-01", next)).IsProblem(409, "ROBOTS_NOT_READY");

        var urgent = await AddAsync(priority: "URGENT");
        await api.DispatchAsync();
        board = await BoardAsync();
        Assert.Equal([urgent], Ids(Next(board, "MED-01")["tasks"]));
        Assert.Equal([next], Ids(board["waiting"]));

        // Home and free: it leaves with the urgent order, and the trip is closed from now on.
        await ApplyAsync(trip, TripExecutionEventType.Completed);
        await api.DispatchAsync();
        Assert.Equal((("ASSIGNED", "MED-01"), "PENDING"), (await TaskAsync(urgent), (await TaskAsync(next)).Status));
        var later = await AddAsync(priority: "URGENT");
        await api.DispatchAsync();
        Assert.Equal("PENDING", (await TaskAsync(later)).Status);
    }

    [Fact]
    public async Task A_charging_robot_gets_its_next_trip_and_leaves_when_it_is_charged()
    {
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        await RobotAsync("MED-01", robot => { robot.State = RobotState.Charging; robot.Battery = 70; });
        var code = await AddAsync();
        await api.DispatchAsync();
        var trip = Next(await BoardAsync(), "MED-01");
        Assert.Equal((false, code), ((bool)trip["ready"]!, Ids(trip["tasks"]).Single()));
        Assert.InRange((trip["leaveAt"]!.GetValue<DateTimeOffset>() - DateTimeOffset.UtcNow).TotalSeconds, 15, 26);   // 25 % at 1 % per second
        await RobotAsync("MED-01", robot => { robot.State = RobotState.Available; robot.Battery = 95; });
        await api.DispatchAsync();
        Assert.Equal(("ASSIGNED", "MED-01"), await TaskAsync(code));
    }

    [Fact]
    public async Task A_free_robot_waits_a_moment_for_more_orders_but_not_with_an_urgent_one()
    {
        await api.SettingAsync("Scheduler.GatherSeconds", "15");
        var code = await AddAsync();
        await api.DispatchAsync();
        var trip = Next(await BoardAsync(), "MED-01");
        Assert.Equal((true, code), ((bool)trip["ready"]!, Ids(trip["tasks"]).Single()));
        Assert.InRange((trip["leaveAt"]!.GetValue<DateTimeOffset>() - DateTimeOffset.UtcNow).TotalSeconds, 5, 15);
        Assert.Empty(await OnTripAsync());

        // The Operator still corrects it.
        Assert.Equal(200, (await oper.PutAsync($"/tasks/{code}", new { quantity = 6, priority = "NORMAL", deadline = "", note = "" })).Status);
        var urgent = await AddAsync(priority: "URGENT");
        await api.DispatchAsync();
        Assert.Equal(("ASSIGNED", "PENDING"), ((await TaskAsync(urgent)).Status, (await TaskAsync(code)).Status));

        api.Clock.Offset = TimeSpan.FromSeconds(16);
        await api.DispatchAsync();
        Assert.Equal("ASSIGNED", (await TaskAsync(code)).Status);
    }

    [Fact]
    public async Task An_appointment_waits_for_its_time_and_other_orders_go_before_it()
    {
        api.Clock.SetLocal(9, 0);
        var later = await AddAsync(deadline: "10:00");
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        await api.DispatchAsync();
        var wait = Waiting(await BoardAsync(), later);
        Assert.Equal(("APPOINTMENT", "10:00", "09:50"), (wait["reason"]!.ToString(), wait["deadline"]!.ToString(), wait["eta"]!.ToString()));
        Assert.Empty(await OnTripAsync());

        var now = await AddAsync(department: "F2-WARD-A");
        await api.DispatchAsync();
        Assert.Equal(("ASSIGNED", "PENDING"), ((await TaskAsync(now)).Status, (await TaskAsync(later)).Status));
        await ApplyAsync(await DeliveredAsync(), TripExecutionEventType.Completed);

        // Ten minutes before the appointment it may arrive, so the robot leaves a little earlier than that.
        api.Clock.SetLocal(9, 46);
        await api.DispatchAsync();
        Assert.Equal("PENDING", (await TaskAsync(later)).Status);
        api.Clock.SetLocal(9, 49);
        await api.DispatchAsync();
        Assert.Equal(("ASSIGNED", "MED-01"), await TaskAsync(later));
        var eta = await api.DbAsync(db => db.DispatchPlanTasks.Where(task => task.Mission.MissionCode == later).Select(task => task.EstimatedDeliveryAt!.Value).SingleAsync());
        Assert.InRange(VietnamTime.Local(eta).TimeOfDay, new TimeSpan(9, 50, 0), new TimeSpan(10, 0, 0));
    }

    [Fact]
    public async Task A_mission_that_will_miss_its_appointment_is_told_once()
    {
        api.Clock.SetLocal(9, 0);
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        await AddAsync(department: "F2-PEDS");
        await api.DispatchAsync();
        var code = await AddAsync(deadline: "09:01");
        for (var look = 0; look < 2; look++) await api.DispatchAsync();
        var wait = Waiting(await BoardAsync(), code);
        Assert.True((int)wait["late"]! > 5, wait.ToJsonString());
        Assert.StartsWith("Chưa có xe thuốc rảnh trên tầng F2", wait["lateReason"]!.ToString(), StringComparison.OrdinalIgnoreCase);
        var told = Assert.Single(await FeedAsync(), text => text.StartsWith($"{code} hẹn 09:01, dự kiến", StringComparison.Ordinal));
        Assert.Contains(wait["eta"]!.ToString(), told);
    }

    [Fact]
    public async Task The_operator_holds_a_mission_back_gives_it_to_a_robot_or_leaves_it_to_the_system()
    {
        var code = await AddAsync();
        var held = await oper.PatchAsync($"/dispatch/tasks/{code}", new { hold = true });
        Assert.Equal((200, "HELD"), (held.Status, Waiting(held.Body!, code)["reason"]!.ToString()));
        await api.DispatchAsync();
        Assert.Equal("PENDING", (await TaskAsync(code)).Status);

        var given = await oper.PatchAsync($"/dispatch/tasks/{code}", new { robotId = "MED-02" });
        Assert.Equal((200, "MED-02"), (given.Status, Waiting(given.Body!, code)["chosenRobot"]!.ToString()));
        await api.DispatchAsync();
        Assert.Equal(("ASSIGNED", "MED-02"), await TaskAsync(code));
        Assert.Equal(1, await api.DbAsync(db => db.DispatchPlans.Select(plan => plan.ManualEditCount).SingleAsync()));
        Assert.Equal((null, null), await api.DbAsync(db => db.Missions.Select(mission => new ValueTuple<Guid?, DateTime?>(mission.PinnedRobotId, mission.HeldAt)).SingleAsync()));
        (await oper.PatchAsync($"/dispatch/tasks/{code}", new { hold = true })).IsProblem(409, "TASK_NOT_PENDING", "Nhiệm vụ đã lên robot, không đổi được nữa (C4)");
        Assert.Equal([$"Operator giao {code} cho MED-02", $"Operator giữ {code} lại ở hàng chờ"], (await FeedAsync()).Where(text => text.StartsWith("Operator gi", StringComparison.Ordinal)));

        // It waits for the chosen robot although another one is free; back to the system any robot takes it.
        var second = await AddAsync();
        Assert.Equal(200, (await oper.PatchAsync($"/dispatch/tasks/{second}", new { robotId = "MED-02" })).Status);
        await api.DispatchAsync();
        Assert.Equal(("PENDING", "CHOSEN"), ((await TaskAsync(second)).Status, Waiting(await BoardAsync(), second)["reason"]!.ToString()));
        Assert.Equal(200, (await oper.PatchAsync($"/dispatch/tasks/{second}", new { })).Status);
        await api.DispatchAsync();
        Assert.Equal(("ASSIGNED", "MED-01"), await TaskAsync(second));
    }

    [Fact]
    public async Task A_choice_of_the_operator_follows_the_rules()
    {
        await oper.PostAsync("/dispatch/pause");
        var code = await AddAsync();
        (await oper.PatchAsync($"/dispatch/tasks/{code}", new { robotId = "SUP-01" })).IsProblem(409, "BR-13_ROBOT_TYPE");
        (await oper.PatchAsync($"/dispatch/tasks/{code}", new { robotId = "MED-03" })).IsProblem(404, "NOT_FOUND", "Không có robot này trên tầng của bạn");
        (await oper.PatchAsync($"/dispatch/tasks/{code}", new { robotId = "MED-99" })).IsProblem(404, "NOT_FOUND");
        (await oper.PatchAsync("/dispatch/tasks/NV-9999", new { hold = true })).IsProblem(404, "NOT_FOUND");
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        (await oper.PatchAsync($"/dispatch/tasks/{code}", new { robotId = "MED-02" })).IsProblem(409, "ROBOTS_NOT_AVAILABLE");
        // BR-11: a robot has four compartments, so the Operator can give it four missions for one trip.
        for (var i = 0; i < 4; i++) Assert.Equal(200, (await oper.PatchAsync($"/dispatch/tasks/{await AddAsync()}", new { robotId = "MED-01" })).Status);
        (await oper.PatchAsync($"/dispatch/tasks/{code}", new { robotId = "MED-01" })).IsProblem(409, "BR-11_SLOT_FULL");

        // The chosen robot breaks down: another one may take its missions.
        await RobotAsync("MED-02", robot => robot.IsConnected = true);
        await RobotAsync("MED-01", robot => robot.State = RobotState.Error);
        await api.DispatchAsync();
        Assert.Equal(["MED-02"], Robots(await BoardAsync()));
    }

    [Fact]
    public async Task Only_an_operator_steps_in_and_only_on_their_floor()
    {
        var code = await AddAsync();
        var supervisor = await api.LoginAsync("Supervisor1");
        foreach (var path in new[] { "/dispatch/pause", "/dispatch/resume" }) Assert.Equal(403, (await supervisor.PostAsync(path)).Status);
        Assert.Equal(403, (await supervisor.PostAsync("/dispatch/robots/MED-01/go", new { taskIds = new[] { code } })).Status);
        Assert.Equal(403, (await supervisor.PatchAsync($"/dispatch/tasks/{code}", new { hold = true })).Status);
        Assert.Equal(204, (await supervisor.GetAsync("/dispatch")).Status);
        Assert.Equal([code], Ids((await supervisor.GetAsync("/dispatch?floor=F2")).Body!["waiting"]));
        (await supervisor.GetAsync("/dispatch?floor=F9")).IsProblem(404, "NOT_FOUND");

        var operator2 = await api.LoginAsync("Operator2");
        Assert.Equal("F3", (await operator2.PostAsync("/dispatch/pause")).Text("floor"));
        Assert.False((bool)(await BoardAsync())["paused"]!);
        (await operator2.PatchAsync($"/dispatch/tasks/{code}", new { hold = true })).IsProblem(404, "NOT_FOUND");
        await api.DispatchAsync();
        (await operator2.PostAsync("/dispatch/robots/MED-02/go", new { taskIds = new[] { code } })).IsProblem(409, "DISPATCH_CHANGED");
        Assert.Empty((await operator2.GetAsync("/plans")).Body!["items"]!.AsArray());
    }

    [Fact]
    public async Task A_mission_that_came_back_goes_before_other_normal_ones()
    {
        await RobotAsync("MED-02", robot => robot.IsConnected = false);
        var (waiting, back) = (await AddAsync(), await AddAsync());
        await api.DbAsync(db => db.Missions.Where(mission => mission.MissionCode == back).ExecuteUpdateAsync(set => set.SetProperty(mission => mission.Status, MissionStatus.Rescheduled)));
        var board = await ChosenAsync();
        Assert.Equal([back], Ids(Next(board, "MED-01")["tasks"]));
        Assert.Equal([waiting], Ids(board["waiting"]));
        Assert.True((bool)Next(board, "MED-01")["tasks"]![0]!["again"]!);
    }

    [Fact]
    public async Task Looking_twice_at_the_same_time_sends_a_robot_once()
    {
        for (var round = 0; round < 3; round++)
        {
            await api.ClearOperationsAsync();
            await AddAsync(); await AddAsync(department: "F2-WARD-A");
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => api.DispatchAsync())));
            Assert.Equal(["MED-01", "MED-02"], (await OnTripAsync()).Order());
            Assert.Equal(2, await api.DbAsync(db => db.RobotCommandOutbox.CountAsync()));
        }
    }

    [Fact]
    public async Task Changes_are_pushed_to_the_floor()
    {
        await using var hub = api.Hub(oper.AccessToken);
        await using var other = api.Hub((await api.LoginAsync("Operator2")).AccessToken);
        var events = new ConcurrentBag<string>();
        hub.On<object>("plan.drafted", _ => events.Add("F2"));
        other.On<object>("plan.drafted", _ => events.Add("F3"));
        await hub.StartAsync();
        await other.StartAsync();
        await hub.InvokeAsync("JoinFloor", "F2");
        await other.InvokeAsync("JoinFloor", "F3");
        await api.DispatchAsync();
        await oper.PostAsync("/dispatch/pause");
        await AddAsync();
        for (var look = 0; look < 3; look++) await api.DispatchAsync();   // the same choice again: nothing new to show
        await Task.Delay(500);
        Assert.Equal(["F2", "F2", "F2"], events.Order());
    }
}
