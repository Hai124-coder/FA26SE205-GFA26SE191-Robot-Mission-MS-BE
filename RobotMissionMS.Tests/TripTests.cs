using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Schedules.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Trips from release to the robot being free again (A4), the trips screen, scheduled routes (A6) and charging (A11).</summary>
[Collection("api")]
public sealed class TripTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<string> AddAsync(string priority = "NORMAL")
    {
        var created = await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    private async Task<Trip> ReleaseAsync()
    {
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        return await api.DbAsync(db => db.Trips.Include(trip => trip.Missions).OrderByDescending(trip => trip.CreatedAt).FirstAsync());
    }

    private async Task ApplyAsync(Trip trip, TripExecutionEventType type, int? stop = null, Guid? mission = null) =>
        Assert.True((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service =>
            service.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, DateTimeOffset.UtcNow, stop, mission)))).IsSuccess, type.ToString());

    private Task<T> DbAsync<T>(Func<RobotMissionDbContext, Task<T>> work) => api.DbAsync(work);
    private async Task<JsonNode> BoardAsync() => (await oper.GetAsync("/trips")).Body!;
    private static JsonNode Active(JsonNode board) => Assert.Single(board["active"]!.AsArray())!;

    [Fact]
    public async Task A_delivery_runs_to_the_end_and_frees_the_robot()
    {
        var code = await AddAsync();
        var trip = await ReleaseAsync();
        var running = Active(await BoardAsync());
        Assert.Equal((trip.TripCode, "DELIVERY", "Giao hàng", "MED-01"), (running["id"]!.ToString(), running["kind"]!.ToString(), running["kindName"]!.ToString(), running["robot"]!["id"]!.ToString()));
        Assert.Equal(("EMPTY", "chưa nạp hàng", 4), (running["slots"]![0]!["state"]!.ToString(), running["sensorText"]!.ToString(), running["slots"]!.AsArray().Count));
        Assert.Equal("Ngăn 2: không dùng", running["slots"]![1]!["title"]!.ToString());
        var stops = running["stops"]!.AsArray();
        Assert.Equal(("Lấy hàng", "Phòng thuốc", 1, true), (stops[0]!["label"]!.ToString(), stops[0]!["locationName"]!.ToString(), (int)stops[0]!["slotsCount"]!, (bool)stops[0]!["current"]!));
        Assert.Equal(("Giao", "Hồi sức tích cực"), (stops[1]!["label"]!.ToString(), stops[1]!["locationName"]!.ToString()));
        Assert.Matches(@"^Đang tới · ~\d\d:\d\d$", stops[0]!["now"]!.ToString());
        Assert.StartsWith(code + " · ", stops[1]!["tasks"]![0]!.ToString());
        Assert.EndsWith(" · đã giao robot", stops[1]!["tasks"]![0]!.ToString());

        await ApplyAsync(trip, TripExecutionEventType.Started);
        Assert.Equal(TripStatus.InProgress, (await DbAsync(db => db.Trips.SingleAsync(value => value.Id == trip.Id))).Status);
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        running = Active(await BoardAsync());
        Assert.Equal("LOADED", running["slots"]![0]!["state"]!.ToString());
        Assert.Matches(@"^còn hàng, khoảng [0-9,]+ kg$", running["sensorText"]!.ToString());
        Assert.True((bool)running["stops"]![0]!["done"]! && (bool)running["stops"]![1]!["current"]!);

        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, 2, trip.Missions.Single().Id);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        Assert.Equal("không còn hàng", Active(await BoardAsync())["sensorText"]!.ToString());
        await ApplyAsync(trip, TripExecutionEventType.Completed);

        Assert.Equal("COMPLETED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        var done = await DbAsync(db => db.Trips.Include(value => value.Robot).SingleAsync(value => value.Id == trip.Id));
        Assert.Equal((TripStatus.Completed, RobotState.Available), (done.Status, done.Robot.State));
        var board = await BoardAsync();
        Assert.Empty(board["active"]!.AsArray());
        var finished = board["finished"]![0]!;
        Assert.Equal((trip.TripCode, "MED-01", "COMPLETED", 2, "Giao hàng"), (finished["id"]!.ToString(), finished["robotId"]!.ToString(), finished["status"]!.ToString(), (int)finished["stops"]!, finished["kindName"]!.ToString()));
        Assert.Equal(20, (int)board["lowBattery"]!);
        Assert.Equal("1/1 hoàn thành", (await oper.GetAsync("/plans")).Body!["items"]![0]!["result"]!.ToString());
    }

    [Fact]
    public async Task The_map_names_the_next_stop_of_the_trip_and_not_a_room_the_robot_only_passes()
    {
        await AddAsync();
        var trip = await ReleaseAsync();
        // On its way the robot reports the junction in front of the waste room.
        var state = new RobotStateMessage("MED-01", DateTimeOffset.UtcNow, 40, 20, 0, 90, 1, "MOVING", trip.TripCode, "J:F2-WASTE", Synced: true);
        async Task<string> ActivityAsync()
        {
            var robot = (await api.ServiceAsync<IRobotService, RobotListResult>(service => service.GetRobotsAsync(new RobotListQuery(), null))).Response!.Single(item => item.RobotCode == "MED-01");
            return robot.ToFrontendRobot(new RobotLiveView(robot, state, true, DateTime.UtcNow), new RobotLiveCatalog()).Activity;
        }

        Assert.Equal($"Tới: Phòng thuốc · {trip.TripCode}", await ActivityAsync());
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        Assert.Equal($"Tới: Hồi sức tích cực · {trip.TripCode}", await ActivityAsync());
    }

    [Fact]
    public async Task The_floor_is_told_how_many_missions_a_finished_trip_delivered()
    {
        await AddAsync();
        await using var hub = api.Hub(oper.AccessToken);
        var heard = new ConcurrentQueue<string>();
        hub.On<JsonElement>("toast", item => heard.Enqueue($"{item.GetProperty("data").GetProperty("screen").GetString()}: {item.GetProperty("data").GetProperty("message").GetString()}"));
        await hub.StartAsync();
        await hub.InvokeAsync("JoinFloor", "F2");
        var trip = await ReleaseAsync();
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, 2, trip.Missions.Single().Id);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        await ApplyAsync(trip, TripExecutionEventType.Completed);
        for (var i = 0; i < 40 && heard.IsEmpty; i++) await Task.Delay(50);
        await Task.Delay(200);
        Assert.Equal([$"SC-17: MED-01 xong chuyến {trip.TripCode}: giao được 1/1 đơn, đang về trạm"], heard);
    }

    [Fact]
    public async Task A_failed_delivery_keeps_the_cargo_until_it_is_back_at_the_pickup()
    {
        var code = await AddAsync();
        var trip = await ReleaseAsync();
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.DeliveryFailed, 2, trip.Missions.Single().Id);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        var running = Active(await BoardAsync());
        Assert.Equal("FAILED_ONBOARD", running["slots"]![0]!["state"]!.ToString());
        Assert.EndsWith(" · giao không thành công", running["stops"]![1]!["tasks"]![0]!.ToString());
        var back = running["stops"]![2]!;
        Assert.Equal(("return", "Mang hàng về", "Phòng thuốc"), (back["kind"]!.ToString(), back["label"]!.ToString(), back["locationName"]!.ToString()));
        Assert.StartsWith(code + " · ", back["tasks"]![0]!.ToString());
        var command = await DbAsync(db => db.RobotCommandOutbox.Where(value => value.CommandType == "RETURN").SingleAsync());
        var payload = System.Text.Json.Nodes.JsonNode.Parse(command.PayloadJson)!;
        Assert.Equal(($"rmms/v1/MED-01/command", trip.TripCode, 3, "RETURN", code), (command.Topic, payload["orderId"]!.ToString(), (int)payload["addStop"]!["seq"]!,
            payload["addStop"]!["action"]!.ToString(), payload["addStop"]!["taskIds"]![0]!.ToString()));
        Assert.Equal("F2-PHARM", payload["addStop"]!["nodeId"]!.ToString());
        // The robot cannot go home before the cargo is handed back.
        Assert.False((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service =>
            service.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, TripExecutionEventType.Completed, DateTimeOffset.UtcNow)))).IsSuccess);
        Assert.Equal(1, await DbAsync(db => db.TripStops.CountAsync(value => value.TripId == trip.Id && value.Action == TripStopAction.Return)));

        await ApplyAsync(trip, TripExecutionEventType.Arrived, 3);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 3);
        var mission = await DbAsync(db => db.Missions.SingleAsync(value => value.MissionCode == code));
        Assert.Equal((MissionStatus.DeliveryFailed, (DateTime?)null), (mission.Status, mission.OnboardSince));
        Assert.NotNull(mission.ReturnedAt);
        Assert.Equal(["REDELIVER", "CANCEL"], (await oper.GetAsync($"/tasks/{code}")).Body!["actions"]!.AsArray().Select(value => value!.ToString()));
        await ApplyAsync(trip, TripExecutionEventType.Completed);
        Assert.Equal("DELIVERY_FAILED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        var done = await DbAsync(db => db.Trips.Include(value => value.Robot).SingleAsync(value => value.Id == trip.Id));
        Assert.Equal((TripStatus.Completed, RobotState.Available), (done.Status, done.Robot.State));
        Assert.Equal("0/1 hoàn thành · 1 không thành công", (await oper.GetAsync("/plans")).Body!["items"]![0]!["result"]!.ToString());
    }

    [Fact]
    public async Task A_robot_back_from_a_trip_drafts_a_plan_for_waiting_missions()
    {
        await AddAsync(priority: "URGENT");
        var waiting = await AddAsync();
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-02").ExecuteUpdateAsync(set => set.SetProperty(robot => robot.IsConnected, false)));
        var trip = await ReleaseAsync();
        foreach (var (type, stop) in new (TripExecutionEventType, int?)[] { (TripExecutionEventType.PickupCompleted, 1), (TripExecutionEventType.StopCompleted, 1), (TripExecutionEventType.Arrived, 2) })
            await ApplyAsync(trip, type, stop);
        await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, 2, trip.Missions.Single().Id);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        Assert.Equal(204, (await oper.GetAsync("/plans/current")).Status);
        await ApplyAsync(trip, TripExecutionEventType.Completed);

        var plan = (await oper.GetAsync("/plans/current")).Body!;
        Assert.Equal(("Tự soạn vì MED-01 vừa rảnh", true), (plan["why"]!.ToString(), (bool)plan["auto"]!));
        Assert.Equal(waiting, plan["trips"]![0]!["tasks"]![0]!["id"]!.ToString());
    }

    [Fact]
    public async Task A6_a_scheduled_route_is_sent_and_ends()
    {
        var runId = await api.DbAsync(async db =>
        {
            var zone = await db.Zones.SingleAsync(value => value.Code == "F2");
            var type = await db.MissionTypes.SingleAsync(value => value.Code == "WASTE_COLLECTION");
            var schedule = new MissionSchedule { Id = Guid.NewGuid(), Name = "Gom rác thử", MissionTypeId = type.Id, ZoneId = zone.Id, DaysOfWeek = [1, 2, 3, 4, 5, 6, 7], RunTime = new TimeOnly(7, 0), IsActive = true, CreatedAt = DateTime.UtcNow };
            var run = new MissionScheduleRun { Id = Guid.NewGuid(), ScheduleId = schedule.Id, ScheduledFor = DateTime.UtcNow, IsManual = false, Status = ScheduleRunStatus.WaitingForRobot, CreatedAt = DateTime.UtcNow,
                RouteSnapshot = """{"missionTypeCode":"WASTE_COLLECTION","floor":"F2","stops":[{"seq":1,"code":"F2-WP-1"},{"seq":2,"code":"F2-WP-2"}]}""" };
            db.MissionSchedules.Add(schedule); db.MissionScheduleRuns.Add(run);
            await db.SaveChangesAsync();
            return run.Id;
        });
        Assert.Equal(ScheduledRouteDispatchResult.Created, await api.ServiceAsync<ScheduledRouteDispatchService, ScheduledRouteDispatchResult>(service => service.DispatchAsync(runId)));
        var trip = await DbAsync(db => db.Trips.Include(value => value.Missions).Include(value => value.Robot).SingleAsync());
        Assert.Equal((TripStatus.Dispatched, TripKind.Waste, "WASTE-01", RobotState.OnTrip), (trip.Status, trip.Kind, trip.Robot.RobotCode, trip.Robot.State));
        Assert.Matches("^CH-\\d+$", trip.TripCode);
        var order = JsonNode.Parse((await DbAsync(db => db.RobotCommandOutbox.SingleAsync(value => value.TripId == trip.Id))).PayloadJson)!;
        Assert.Equal(["ROUTE_POINT", "ROUTE_POINT"], order["stops"]!.AsArray().Select(stop => stop!["action"]!.ToString()));
        Assert.Equal(["F2-WP-1", "F2-WP-2"], order["stops"]!.AsArray().Select(stop => stop!["nodeId"]!.ToString()));
        var running = Active(await BoardAsync());
        Assert.Equal(("Gom rác", "Gom rác"), (running["kindName"]!.ToString(), running["stops"]![0]!["label"]!.ToString()));
        Assert.Null(running["slots"]);

        await ApplyAsync(trip, TripExecutionEventType.Started);
        foreach (var stop in new[] { 1, 2 })
        {
            await ApplyAsync(trip, TripExecutionEventType.Arrived, stop);
            await ApplyAsync(trip, TripExecutionEventType.StopCompleted, stop);
        }
        await ApplyAsync(trip, TripExecutionEventType.Completed);
        var done = await DbAsync(db => db.Trips.Include(value => value.Missions).Include(value => value.Robot).SingleAsync());
        Assert.Equal((TripStatus.Completed, MissionStatus.Completed, RobotState.Available), (done.Status, done.Missions.Single().Status, done.Robot.State));
    }

    [Fact]
    public async Task A11_a_robot_sent_to_charge_with_a_full_battery_is_freed_once_it_confirmed_CHARGE()
    {
        var robotId = await DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-01").Select(robot => robot.Id).SingleAsync());
        Task<bool> Report(string status) => api.ServiceAsync<IChargingSessionService, bool>(service => service.FollowRobotAsync(robotId, status, 100, DateTime.UtcNow));

        Assert.Equal(200, (await oper.PostAsync("/robots/MED-01/charge")).Status);
        Assert.False(await Report("IDLE"));
        await DbAsync(db => db.RobotCommandOutbox.Where(command => command.RobotId == robotId && command.CommandType == "CHARGE")
            .ExecuteUpdateAsync(set => set.SetProperty(command => command.Status, RobotCommandOutboxStatus.Delivered).SetProperty(command => command.DeliveredAt, DateTime.UtcNow.AddSeconds(-1))));
        Assert.False(await Report("RETURNING"));
        Assert.True(await Report("IDLE"));
        var session = await DbAsync(db => db.ChargingSessions.Include(value => value.Robot).SingleAsync(value => value.RobotId == robotId));
        Assert.Equal((ChargingSessionStatus.Completed, RobotState.Available, 100), (session.Status, session.Robot.State, session.BatteryAtEnd));
    }

    [Fact]
    public void A_short_CHARGING_report_is_written_before_the_status_that_followed_it()
    {
        var clock = new TestClock();
        var store = new RobotLiveStore(clock);
        store.SetRobots([new RobotListItemResponse { Id = Guid.NewGuid(), RobotCode = "MED-01", Type = "MED_CART", TypeName = "Xe thuốc", Floor = "F2", FloorName = "F2", State = "CHARGING", IsConnected = true, Battery = 100 }]);
        RobotStateMessage State(string status) => new("MED-01", clock.GetUtcNow(), 1, 1, 0, 100, 0, status);
        store.Accept(State("IDLE"), out _, out _);
        foreach (var item in store.TakeDue()) store.MarkPersisted(item);
        Assert.False(store.Find("MED-01")!.Charged);

        foreach (var status in new[] { "RETURNING", "CHARGING", "IDLE" }) store.Accept(State(status), out _, out _);
        Assert.True(store.Find("MED-01")!.Charged);
        var due = store.TakeDue();
        Assert.Equal(["CHARGING"], due.Select(item => item.State!.Status));
        foreach (var item in due) store.MarkPersisted(item);
        Assert.True(store.Find("MED-01")!.Charged);
        due = store.TakeDue();
        Assert.Equal(["IDLE"], due.Select(item => item.State!.Status));
        foreach (var item in due) store.MarkPersisted(item);
        Assert.False(store.Find("MED-01")!.Charged);
    }

    [Fact]
    public async Task A11_a_charging_session_follows_the_robot_and_frees_it()
    {
        var robotId = await DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-01").Select(robot => robot.Id).SingleAsync());
        Task<bool> Report(string status, int battery) => api.ServiceAsync<IChargingSessionService, bool>(service => service.FollowRobotAsync(robotId, status, battery, DateTime.UtcNow));
        Task<(RobotState, ChargingSessionStatus)> StateAsync() => DbAsync(async db => (
            (await db.Robots.SingleAsync(robot => robot.Id == robotId)).State,
            (await db.ChargingSessions.OrderByDescending(session => session.QueuedAt).FirstAsync(session => session.RobotId == robotId)).Status));

        Assert.Equal(200, (await oper.PostAsync("/robots/MED-01/charge")).Status);
        Assert.Equal((RobotState.Charging, ChargingSessionStatus.Queued), await StateAsync());
        (await oper.PostAsync("/robots/MED-01/charge")).IsProblem(409, "ROBOT_CHARGING_SESSION_IN_PROGRESS", "Robot đang có lượt sạc");
        Assert.False(await Report("CHARGING", 40));
        Assert.Equal((RobotState.Charging, ChargingSessionStatus.Charging), await StateAsync());
        Assert.True(await Report("IDLE", 95));
        Assert.Equal((RobotState.Available, ChargingSessionStatus.Completed), await StateAsync());
        Assert.Equal(95, (await DbAsync(db => db.Robots.SingleAsync(robot => robot.Id == robotId))).Battery);

        // Sent with CHARGE: IDLE or RETURNING before the station does not end the session (contracts/mqtt.md v0.9).
        Assert.Equal(200, (await oper.PostAsync("/robots/MED-01/charge")).Status);
        Assert.Equal("CHARGE", await DbAsync(db => db.RobotCommandOutbox.Where(command => command.RobotId == robotId).OrderByDescending(command => command.CreatedAt).Select(command => command.CommandType).FirstAsync()));
        Assert.False(await Report("IDLE", 96));
        Assert.False(await Report("RETURNING", 96));
        Assert.Equal((RobotState.Charging, ChargingSessionStatus.Queued), await StateAsync());
        Assert.False(await Report("CHARGING", 96));
        Assert.True(await Report("IDLE", 96));
        Assert.Equal((RobotState.Available, ChargingSessionStatus.Completed), await StateAsync());

        Assert.Equal(200, (await oper.PostAsync("/robots/MED-01/charge")).Status);
        Assert.True(await Report("MOVING", 96));
        Assert.Equal((RobotState.Available, ChargingSessionStatus.Interrupted), await StateAsync());
        Assert.False(await Report("IDLE", 96));
    }
}
