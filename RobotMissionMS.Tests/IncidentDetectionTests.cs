using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>
/// Phiên 6b: incidents raised and closed from what the robot reports, the RETURN stop, charging followed from the robot, and the timers
/// the backend owns (B5 heartbeat, BROKER_DOWN) on a fake clock. Events go through RobotEventWorker as they come from MQTT.
/// </summary>
[Collection("api")]
public sealed class IncidentDetectionTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;
    private RobotEventWorker? worker;
    private RobotEventQueue queue = null!;
    private RobotLiveStore live = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
        live = new RobotLiveStore();
        live.SetRobots(await RobotsAsync());
        queue = new RobotEventQueue();
        worker = new RobotEventWorker(api.Services.GetRequiredService<IServiceScopeFactory>(), queue, live,
            api.Services.GetRequiredService<NpgsqlDataSource>(), Options.Create(new MqttOptions { Enabled = true }), NullLogger<RobotEventWorker>.Instance);
        await worker.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        if (worker is not null) await worker.StopAsync(default);
    }

    // ---------- A1, A2 and the RETURN stop ----------

    [Fact]
    public async Task A1_is_raised_once_and_closes_when_the_department_takes_the_cargo()
    {
        var (trip, code) = await StartedAsync();
        Send(trip, "ARRIVED", stop: 2);
        Send(trip, "NOT_RECEIVED", stop: 2, tasks: [code]);
        Send(trip, "NOT_RECEIVED", stop: 2, tasks: [code]); // QoS 1 may deliver twice
        var alert = await OpenAsync("NOT_RECEIVED");
        await IdleAsync();
        Assert.Equal(1, await CountAsync("NOT_RECEIVED"));
        Assert.Equal((IncidentAction.GoOn, IncidentCargoState.Onboard, IncidentPhase.Decide), (alert.SuggestedAction, alert.CargoState, alert.Phase));
        Assert.Contains("Hồi sức tích cực chưa lấy hàng sau", alert.Message);
        Assert.Contains("ngăn 1 vẫn còn hàng", alert.Message);
        Assert.Equal(trip.Missions.Single().Id, (await api.DbAsync(db => db.AlertMissions.SingleAsync(link => link.AlertId == alert.Id))).MissionId);

        Send(trip, "SLOT", slot: 1, occupied: false, taskId: code);
        Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: true);
        var closed = await ClosedAsync(alert.Id);
        Assert.Equal("Khoa đã lấy hàng, cảm biến báo ngăn trống", closed.ResolutionNote);
        Assert.NotNull(closed.AutoResolvedAt);
        Assert.Equal("COMPLETED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        Assert.False(await api.DbAsync(db => db.ActivityLogs.AnyAsync(log => log.Action == "TRIP_DEPARTED_WITHOUT_BUTTON")));
    }

    [Fact]
    public async Task A1_grace_runs_out_then_the_cargo_goes_back_to_the_pickup_and_the_robot_charges()
    {
        var (trip, code) = await StartedAsync();
        var waiting = await AddAsync(); // must not be drafted for a robot that charges
        Send(trip, "ARRIVED", stop: 2);
        Send(trip, "NOT_RECEIVED", stop: 2, tasks: [code]);
        var alert = await OpenAsync("NOT_RECEIVED");
        Send(trip, "DELIVERY_FAILED", stop: 2, tasks: [code]);
        var closed = await ClosedAsync(alert.Id);
        Assert.Equal("Operator không phản hồi trong 2 phút, robot tự đi tiếp", closed.ResolutionNote);
        await WaitAsync(() => api.DbAsync(db => db.RobotCommandOutbox.AnyAsync(value => value.CommandType == "RETURN")));
        var task = (await oper.GetAsync($"/tasks/{code}")).Body!;
        Assert.Equal(("DELIVERY_FAILED", true), (task["status"]!.ToString(), (bool)task["onboard"]!));
        Assert.Contains(await FeedAsync(), text => text == "MED-01 mang 1 ngăn chưa giao được về Phòng thuốc");

        Send(trip, "ARRIVED", stop: 3);
        Send(trip, "SLOT", slot: 1, occupied: false, taskId: code);
        Send(trip, "STOP_DONE", stop: 3, by: "SENSOR", tasks: [code], action: "RETURN");
        await WaitAsync(() => api.DbAsync(db => db.Missions.AnyAsync(value => value.MissionCode == code && value.ReturnedAt != null)));
        Assert.Contains(await FeedAsync(), text => text.StartsWith($"MED-01 đã trả 1 ngăn về Phòng thuốc ({code})"));
        Assert.Equal(["REDELIVER", "CANCEL"], (await oper.GetAsync($"/tasks/{code}")).Body!["actions"]!.AsArray().Select(value => value!.ToString()));

        Send(trip, "RETURNED", status: "CHARGING");
        await WaitAsync(async () => (await TripAsync(trip.Id)).Status == TripStatus.Completed);
        var robot = await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == trip.RobotId));
        Assert.Equal(RobotState.Charging, robot.State);
        Assert.DoesNotContain(await FeedAsync(), text => text == "MED-01 đã về trạm, sẵn sàng");
        var session = await api.DbAsync(db => db.ChargingSessions.SingleAsync(value => value.RobotId == robot.Id));
        Assert.Equal(ChargingSessionStatus.Charging, session.Status);
        Assert.Equal(204, (await oper.GetAsync("/plans/current")).Status);

        // Back to IDLE at 95 %: the session ends, the robot is free and the waiting mission can be planned for it.
        Assert.True(await api.ServiceAsync<IChargingSessionService, bool>(service => service.FollowRobotAsync(robot.Id, "IDLE", 95, DateTime.UtcNow)));
        Assert.Equal(RobotState.Available, (await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == robot.Id))).State);
        Assert.Equal(ChargingSessionStatus.Completed, (await api.DbAsync(db => db.ChargingSessions.SingleAsync(value => value.Id == session.Id))).Status);
        Assert.Equal("PENDING", (await oper.GetAsync($"/tasks/{waiting}")).Text("status"));
    }

    [Fact]
    public async Task A_robot_that_goes_home_without_the_return_stop_still_ends_its_trip()
    {
        var (trip, code) = await StartedAsync();
        Send(trip, "ARRIVED", stop: 2);
        Send(trip, "DELIVERY_FAILED", stop: 2, tasks: [code]);
        await WaitAsync(() => api.DbAsync(db => db.TripStops.AnyAsync(value => value.TripId == trip.Id && value.Action == TripStopAction.Return)));
        Send(trip, "RETURNED", status: "IDLE");
        await WaitAsync(async () => (await TripAsync(trip.Id)).Status == TripStatus.Completed);
        Assert.Equal(TripStopStatus.Skipped, (await api.DbAsync(db => db.TripStops.SingleAsync(value => value.TripId == trip.Id && value.Action == TripStopAction.Return))).Status);
        Assert.NotNull((await api.DbAsync(db => db.Missions.SingleAsync(value => value.MissionCode == code))).ReturnedAt);
        Assert.Equal(RobotState.Available, (await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == trip.RobotId))).State);
    }

    [Fact]
    public async Task A2_the_robot_left_without_the_button()
    {
        var (trip, code) = await StartedAsync();
        Send(trip, "ARRIVED", stop: 2);
        Send(trip, "SLOT", slot: 1, occupied: false, taskId: code);
        Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: false);
        await WaitAsync(() => api.DbAsync(db => db.ActivityLogs.AnyAsync(log => log.Action == "TRIP_DEPARTED_WITHOUT_BUTTON")));
        Assert.Contains(await FeedAsync(), text => text == "MED-01 tại Hồi sức tích cực: ngăn đã trống nhưng không ai bấm nút, robot tự đi sau 15 giây (A2)");
        Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync()));
    }

    [Fact]
    public async Task The_order_gives_the_robot_the_seconds_it_counts()
    {
        await AddAsync();
        var trip = await ReleaseAsync();
        var payload = JsonNode.Parse((await api.DbAsync(db => db.RobotCommandOutbox.SingleAsync(value => value.TripId == trip.Id))).PayloadJson)!;
        var pickup = payload["stops"]![0]!;
        var drop = payload["stops"]![1]!;
        var loading = await api.DbAsync(db => db.SystemSettings.Where(value => value.Key == "Pickup.LoadingSeconds").Select(value => value.Value).SingleOrDefaultAsync());
        Assert.Equal(("PICKUP", int.TryParse(loading, out var seconds) ? seconds : 60, null), (pickup["action"]!.ToString(), (int)pickup["timeoutSec"]!, pickup["graceSec"]));
        var wait = await api.DbAsync(db => db.Missions.Where(value => value.TripId == trip.Id).Select(value => value.MissionType.WaitTimeoutSec).SingleAsync());
        Assert.Equal(("DELIVER", wait, 120, 15), (drop["action"]!.ToString(), (int)drop["timeoutSec"]!, (int)drop["graceSec"]!, (int)drop["departSec"]!));
    }

    // ---------- A5 ----------

    [Fact]
    public async Task A5_is_raised_and_closes_when_the_pickup_is_loaded()
    {
        var (trip, code) = await ReleasedAsync();
        Send(trip, "STARTED");
        Send(trip, "ARRIVED", stop: 1);
        Send(trip, "PICKUP_SHORT", stop: 1, tasks: [code]);
        var alert = await OpenAsync("PICKUP_SHORT");
        Assert.Equal((IncidentAction.WaitMore, IncidentCargoState.Pickup), (alert.SuggestedAction, alert.CargoState));
        Assert.Contains("hết thời gian xếp hàng mà ngăn 1 chưa có hàng", alert.Message);
        Send(trip, "STOP_DONE", stop: 1, by: "SENSOR", tasks: [code], action: "PICKUP");
        Assert.Equal("Phòng thuốc đã xếp đủ hàng, MED-01 đi giao", (await ClosedAsync(alert.Id)).ResolutionNote);
        Assert.Equal("IN_PROGRESS", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
    }

    [Fact]
    public async Task A5_left_by_the_robot_sends_the_missing_missions_back_to_the_queue()
    {
        var (trip, code) = await ReleasedAsync();
        Send(trip, "STARTED");
        Send(trip, "ARRIVED", stop: 1);
        Send(trip, "PICKUP_SHORT", stop: 1, tasks: [code]);
        var alert = await OpenAsync("PICKUP_SHORT");
        Send(trip, "PICKUP_FAILED", stop: 1, tasks: [code]);
        Assert.StartsWith("Operator không phản hồi, robot đi với phần đã có", (await ClosedAsync(alert.Id)).ResolutionNote);
        await WaitAsync(async () => (await oper.GetAsync($"/tasks/{code}")).Text("status") == "RESCHEDULED");
        // The pickup closes right after the incident, in the next transaction of the worker.
        await WaitAsync(async () => (await api.DbAsync(db => db.TripStops.Where(value => value.TripId == trip.Id).OrderBy(value => value.Seq).Select(value => value.Status).ToListAsync()))
            .SequenceEqual([TripStopStatus.Done, TripStopStatus.Skipped]));
        // The robot still passes the skipped department on its route, then goes home.
        Send(trip, "ARRIVED", stop: 2);
        Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [], action: "DELIVER", button: false);
        Send(trip, "RETURNED", status: "IDLE");
        await WaitAsync(async () => (await TripAsync(trip.Id)).Status == TripStatus.Completed);
        Assert.False(await api.DbAsync(db => db.ActivityLogs.AnyAsync(log => log.Action == "TRIP_DEPARTED_WITHOUT_BUTTON")), "no A2 at a skipped stop");
    }

    // ---------- B6 ----------

    [Fact]
    public async Task B6_low_battery_on_a_trip_warns_then_critical_battery_is_a_fault()
    {
        var (trip, _) = await StartedAsync();
        Send(trip, "BATTERY_LOW", battery: 14);
        var low = await OpenAsync("LOW_BATTERY");
        Assert.Equal(IncidentAction.Notify, low.SuggestedAction);
        Assert.Contains("pin còn 14% khi đang chạy chuyến " + trip.TripCode, low.Message);

        Send(trip, "BATTERY_CRITICAL", battery: 9);
        Assert.StartsWith("Pin xuống 9%", (await ClosedAsync(low.Id)).ResolutionNote);
        var fault = await OpenAsync("LOW_BATTERY");
        Assert.NotEqual(low.Id, fault.Id);
        Assert.Equal(IncidentAction.Human, fault.SuggestedAction); // B2: the cargo is on the robot
        Assert.Equal(RobotState.Error, (await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == trip.RobotId))).State);
        Send(trip, "BATTERY_CRITICAL", battery: 8);
        await IdleAsync();
        Assert.Equal(1, await api.DbAsync(db => db.Alerts.CountAsync(value => value.AlertType == "LOW_BATTERY" && value.Status != AlertStatus.Resolved)));
    }

    [Fact]
    public async Task B6_is_not_raised_for_an_idle_robot_nor_twice_after_a_scenario()
    {
        var robot = await RobotAsync("MED-01");
        queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, "BATTERY_LOW", Battery: 14));
        await IdleAsync();
        Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync()));

        // B6C of /dev/scenarios raises, then the robot it sent FAULT BATTERY 8 to reports the same.
        await api.ServiceAsync<IIncidentCommandService, IncidentCommandResult>(service => service.RaiseAsync(new RaiseIncidentRequest
            { Type = "LOW_BATTERY", RobotId = robot.Id, AsFault = true, RobotError = true, ScenarioCode = "B6C" }));
        queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, "BATTERY_CRITICAL", Battery: 8));
        await IdleAsync();
        Assert.Equal(1, await api.DbAsync(db => db.Alerts.CountAsync(value => value.Status != AlertStatus.Resolved)));
    }

    // ---------- Errors reported in state ----------

    [Fact]
    public async Task An_obstacle_the_robot_clears_ends_at_the_next_try()
    {
        var (trip, _) = await StartedAsync();
        Assert.Contains(Faulted("OBSTACLE"), item => item.Type == "FAULTED" && item.Error == "OBSTACLE");
        Send(trip, "FAULTED", error: "OBSTACLE");
        var alert = await OpenAsync("OBSTACLE");
        Assert.Equal(IncidentPhase.Self, alert.Phase);
        Assert.False(await api.DbAsync(db => db.RobotCommandOutbox.AnyAsync(value => value.CommandType == "STOP")), "the robot already stands still");

        Send(trip, "RECOVERED", error: "OBSTACLE");
        await WaitAsync(() => api.DbAsync(db => db.AlertTimelineEntries.AnyAsync(entry => entry.AlertId == alert.Id && entry.Note!.Contains("báo đã gỡ"))));
        await AdvanceAsync(9);
        var closed = await ClosedAsync(alert.Id);
        Assert.StartsWith("MED-01 tự xử lý thành công sau 1 lần", closed.ResolutionNote);
    }

    [Fact]
    public async Task An_obstacle_not_cleared_after_three_tries_waits_for_the_operator_and_other_errors_are_faults()
    {
        var (trip, _) = await StartedAsync();
        Send(trip, "FAULTED", error: "OBSTACLE");
        var alert = await OpenAsync("OBSTACLE");
        await AdvanceAsync(9);
        await AdvanceAsync(8);
        await AdvanceAsync(8);
        var decide = await api.DbAsync(db => db.Alerts.SingleAsync(value => value.Id == alert.Id));
        Assert.Equal((IncidentPhase.Decide, AlertSeverity.Critical), (decide.Phase, decide.Severity));
        Assert.Equal(RobotState.Error, (await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == trip.RobotId))).State);

        var other = await RobotAsync("MED-02");
        queue.Enqueue(new RobotEventMessage("MED-02", DateTimeOffset.UtcNow, "FAULTED", Error: "MOTOR"));
        await WaitAsync(() => api.DbAsync(db => db.Alerts.AnyAsync(value => value.AlertType == "FAULT" && value.RobotId == other.Id)));
        Assert.Equal(RobotState.Error, (await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == other.Id))).State);
        Assert.Empty(Faulted("OPERATOR_STOP"));
        Assert.Empty(Faulted("BATTERY_CRITICAL"));

        // Nobody has acted yet and the way is clear after all (or the message waited while the API was down): the robot drives, so the incident ends.
        Send(trip, "RECOVERED", error: "OBSTACLE");
        Assert.Equal("MED-01 báo đã hết vật cản trên đường, tiếp tục chuyến", (await ClosedAsync(alert.Id)).ResolutionNote);
        Assert.Equal((RobotState.OnTrip, 1), ((await RobotAsync("MED-01")).State, await CommandCountAsync("RESUME")));
    }

    [Fact]
    public async Task The_operator_says_the_way_is_clear_and_the_robot_goes_on_with_its_cargo()
    {
        var (trip, _) = await StartedAsync();
        Send(trip, "FAULTED", error: "OBSTACLE");
        var alert = await OpenAsync("OBSTACLE");
        // While the robot still tries by itself there is nothing to decide.
        (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "RESUME" })).IsProblem(409, "ACTION_NOT_ALLOWED");
        foreach (var seconds in new[] { 9, 8, 8 }) await AdvanceAsync(seconds);
        var before = await api.DbAsync(db => db.Missions.Where(value => value.TripId == trip.Id).OrderBy(value => value.MissionCode)
            .Select(value => new { value.MissionCode, value.Status, value.OnboardSince }).ToListAsync());
        var option = (await oper.GetAsync($"/incidents/{alert.AlertCode}")).Body!["decision"]!["options"]!.AsArray().Single(value => value!["action"]!.ToString() == "RESUME")!;
        Assert.Equal(("Đường đã thông, cho robot chạy tiếp", false), (option["label"]!.ToString(), option["disabled"]!.GetValue<bool>()));

        // Without a connection the command would be lost, so the incident stays open.
        await ConnectAsync(false);
        option = (await oper.GetAsync($"/incidents/{alert.AlertCode}")).Body!["decision"]!["options"]!.AsArray().Single(value => value!["action"]!.ToString() == "RESUME")!;
        Assert.True(option["disabled"]!.GetValue<bool>());
        (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "RESUME" })).IsProblem(409, "ROBOTS_OFFLINE");
        Assert.Equal(0, await CommandCountAsync("RESUME"));

        await ConnectAsync(true);
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "RESUME" })).Status);
        Assert.Equal("Operator xác nhận đã gỡ vật cản trên đường, MED-01 tiếp tục chuyến", (await ClosedAsync(alert.Id)).ResolutionNote);
        var command = await api.DbAsync(db => db.RobotCommandOutbox.SingleAsync(value => value.CommandType == "RESUME"));
        Assert.Contains("OPERATOR", command.PayloadJson);
        Assert.Equal(RobotState.OnTrip, (await RobotAsync("MED-01")).State);
        Assert.Equal(TripStatus.InProgress, await api.DbAsync(db => db.Trips.Where(value => value.Id == trip.Id).Select(value => value.Status).SingleAsync()));
        Assert.Equal(before, await api.DbAsync(db => db.Missions.Where(value => value.TripId == trip.Id).OrderBy(value => value.MissionCode)
            .Select(value => new { value.MissionCode, value.Status, value.OnboardSince }).ToListAsync()));

        Task ConnectAsync(bool on) => api.DbAsync(db => db.Robots.Where(value => value.RobotCode == "MED-01").ExecuteUpdateAsync(set => set.SetProperty(value => value.IsConnected, on)));
    }

    [Fact]
    public async Task A_robot_waits_for_the_person_sent_to_it_even_when_the_way_is_clear_again()
    {
        var (trip, _) = await StartedAsync();
        Send(trip, "FAULTED", error: "OBSTACLE");
        var alert = await OpenAsync("OBSTACLE");
        foreach (var seconds in new[] { 9, 8, 8 }) await AdvanceAsync(seconds);
        var name = (await oper.GetAsync($"/incidents/{alert.AlertCode}")).Body!["decision"]!["operators"]![0]!["name"]!.ToString();
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "ACCEPT", assignee = name })).Status);
        Assert.Equal(1, await CommandCountAsync("STOP"));

        Send(trip, "RECOVERED", error: "OBSTACLE");
        await IdleAsync();
        Assert.Equal(IncidentPhase.Human, (await api.DbAsync(db => db.Alerts.SingleAsync(value => value.Id == alert.Id))).Phase);
        Assert.Equal((RobotState.Error, 0), ((await RobotAsync("MED-01")).State, await CommandCountAsync("RESUME")));
    }

    [Fact]
    public async Task A_robot_that_restarts_on_a_trip_raises_one_fault_and_the_operator_frees_it()
    {
        var (trip, code) = await StartedAsync();
        var clock = new TestClock();
        var store = new RobotLiveStore(clock);
        store.SetRobots(await RobotsAsync());
        store.Accept(State("MED-01", clock) with { Status = "MOVING", OrderId = trip.TripCode }, out _, out _);
        store.Accept(State("MED-01", clock) with { Synced = false }, out _, out var restarted);
        store.Accept(State("MED-01", clock) with { Synced = false }, out _, out var again); // repeated until INIT
        store.Accept(State("MED-02", clock) with { Synced = false }, out _, out var idle);  // no trip: nothing to lose
        Assert.Single(restarted, item => item.Type == "RESTARTED" && item.OrderId == trip.TripCode);
        Assert.DoesNotContain(again, item => item.Type == "RESTARTED");
        Assert.DoesNotContain(idle, item => item.Type == "RESTARTED");

        foreach (var item in restarted) queue.Enqueue(item);
        var alert = await OpenAsync("FAULT");
        Assert.Equal(trip.Id, alert.TripId);
        Assert.Equal(RobotState.Error, (await RobotAsync("MED-01")).State);

        // The trip that hung before (only STOP/RESUME, cancel 409) now ends through the incident, as for a broken robot with cargo on board.
        Assert.Equal(IncidentAction.Human, alert.SuggestedAction);
        var name = (await oper.GetAsync($"/incidents/{alert.AlertCode}")).Body!["decision"]!["operators"]![0]!["name"]!.ToString();
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "ACCEPT", assignee = name })).Status);
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "HUMAN_DONE", after = "MAINTENANCE" })).Status);
        Assert.Equal(TripStatus.Aborted, (await TripAsync(trip.Id)).Status);
        Assert.Equal("COMPLETED_BY_HUMAN", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        Assert.Equal(RobotState.Maintenance, (await RobotAsync("MED-01")).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // nobody came: the goods are still on the robot
    public async Task A_robot_that_restarts_on_its_way_home_raises_a_fault_only_with_goods_on_board(bool taken)
    {
        var (trip, code) = await StartedAsync();
        Send(trip, "ARRIVED", stop: 2);
        if (taken) Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: true);
        else Send(trip, "DELIVERY_FAILED", stop: 2, tasks: [code]);
        await WaitAsync(async () => (await oper.GetAsync($"/tasks/{code}")).Text("status") == (taken ? "COMPLETED" : "DELIVERY_FAILED"));

        Send(trip, "RESTARTED");
        if (!taken)
        {
            Assert.Equal(trip.Id, (await OpenAsync("FAULT")).TripId);
            return;
        }
        await WaitAsync(async () => (await TripAsync(trip.Id)).Status == TripStatus.Completed);
        Assert.Equal(RobotState.Available, (await RobotAsync("MED-01")).State);
        Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync()));
    }

    // ---------- Messages that did not arrive ----------

    [Fact]
    public async Task A_robot_that_delivered_while_it_was_offline_ends_its_trip_when_it_is_back()
    {
        var (trip, code) = await StartedAsync();
        var clock = new TestClock();
        var store = new RobotLiveStore(clock);
        store.SetRobots(await RobotsAsync());
        store.Accept(State("MED-01", clock) with { Status = "MOVING", OrderId = trip.TripCode }, out _, out _);
        store.MarkOffline("MED-01");
        clock.Offset += TimeSpan.FromMinutes(2);
        // Heard of again at its station: first the events it kept, then its state. RETURNING was never seen.
        Send(trip, "SLOT", slot: 1, occupied: false, taskId: code);
        Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: true);
        store.Accept(State("MED-01", clock) with { Status = "CHARGING" }, out _, out var derived);
        Assert.Equal(["RETURNED", "RECONNECTED"], derived.Select(item => item.Type));
        foreach (var item in derived) queue.Enqueue(item);

        await WaitAsync(async () => (await TripAsync(trip.Id)).Status == TripStatus.Completed);
        Assert.Equal("COMPLETED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        Assert.Equal(RobotState.Charging, (await RobotAsync("MED-01")).State);
        Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync()));
    }

    [Fact]
    public async Task MQTT_messages_are_taken_only_once_the_robots_are_known()
    {
        // The broker hands over the events of the time the backend was down as soon as it connects; without the robots they were lost.
        var store = new RobotLiveStore();
        using var subscriber = new RobotMqttSubscriberWorker(Options.Create(new MqttOptions { Enabled = true, Host = "127.0.0.1", Port = 1 }), store,
            api.Services.GetRequiredService<RobotLivePublisher>(), queue, api.Services.GetRequiredService<IRobotCommandPublisher>(), NullLogger<RobotMqttSubscriberWorker>.Instance);
        await subscriber.StartAsync(default);
        await Task.Delay(500);
        Assert.False(store.IsBrokerLost, "it tried to connect before the robots were read");
        store.SetRobots(await RobotsAsync());
        await WaitAsync(() => Task.FromResult(store.IsBrokerLost)); // it connects now, and nothing listens on this port
        await subscriber.StopAsync(default);
    }

    [Fact]
    public async Task A_robot_free_on_an_open_trip_becomes_a_fault_the_operator_can_end()
    {
        var (trip, code) = await StartedAsync();
        var (clock, store, monitor) = await MonitorAsync();
        await FreeForAsync(12);
        Assert.Equal(0, await CountAsync("FAULT"));
        await FreeForAsync(4);
        var alert = await OpenAsync("FAULT");
        // A message got lost, so nobody knows where the cargo is: the Operator says it first, even though the robot is connected.
        Assert.Equal((trip.Id, IncidentAction.AsFault, IncidentCargoState.Onboard), (alert.TripId, alert.SuggestedAction, alert.CargoState));
        var detail = (await oper.GetAsync($"/incidents/{alert.AlertCode}")).Body!;
        Assert.Contains(detail["timeline"]!.AsArray(), entry => entry!["text"]!.ToString().StartsWith($"MED-01 báo đang rảnh nhưng chuyến {trip.TripCode} chưa xong"));
        Assert.Equal(RobotState.Error, (await RobotAsync("MED-01")).State);
        Assert.Empty(detail["decision"]!["options"]!.AsArray());
        Assert.Equal(code, detail["decision"]!["cargoCheck"]!["tasks"]!.AsArray().Single()!["id"]!.ToString());
        (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "ACCEPT" })).IsProblem(400, "VALIDATION");
        var looked = await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "ACCEPT", cargo = "ONBOARD" });
        Assert.Equal((200, "HUMAN"), (looked.Status, looked.Body!["incident"]!["decision"]!["proposal"]!["action"]!.ToString()));

        var name = detail["decision"]!["operators"]![0]!["name"]!.ToString();
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "ACCEPT", assignee = name })).Status);
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "HUMAN_DONE", after = "CHARGE" })).Status);
        Assert.Equal((TripStatus.Aborted, "COMPLETED_BY_HUMAN"), ((await TripAsync(trip.Id)).Status, (await oper.GetAsync($"/tasks/{code}")).Text("status")));

        async Task FreeForAsync(int seconds)
        {
            store.Accept(State("MED-01", clock), out _, out _);
            await monitor.TickAsync(default);
            clock.Offset += TimeSpan.FromSeconds(seconds);
            store.Accept(State("MED-01", clock), out _, out _);
            await monitor.TickAsync(default);
            await IdleAsync();
        }
    }

    [Fact]
    public async Task A_stalled_trip_is_not_handed_to_another_robot_before_someone_looked()
    {
        // The last message was the order being taken; the robot may as well have delivered since. MED-02 is free.
        var (trip, code) = await ReleasedAsync();
        await api.DbAsync(db => db.RobotCommandOutbox.Where(row => row.TripId == trip.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RobotCommandOutboxStatus.Delivered)));
        queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, "STALLED", trip.TripCode, Status: "IDLE"));
        var alert = await OpenAsync("FAULT");
        Assert.Equal((IncidentAction.AsFault, IncidentCargoState.Pickup), (alert.SuggestedAction, alert.CargoState));
        Assert.Equal(1, await api.DbAsync(db => db.Trips.CountAsync()));

        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "AS_FAULT", cargo = "PICKUP" })).Status);
        Assert.Equal("MED-02", (await oper.GetAsync($"/tasks/{code}")).Text("robotId"));
        Assert.Equal(AlertStatus.Resolved, (await api.DbAsync(db => db.Alerts.SingleAsync(value => value.Id == alert.Id))).Status);
    }

    [Fact]
    public async Task A_person_is_not_kept_on_a_delivery_the_robot_made_while_it_was_lost()
    {
        var (trip, code) = await StartedAsync();
        var alert = await GivenUpAsync(trip, "ONBOARD");
        var name = (await oper.GetAsync($"/incidents/{alert}")).Body!["decision"]!["operators"]![0]!["name"]!.ToString();
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert}/actions", new { action = "ACCEPT", assignee = name })).Status);

        // The robot delivered and went home before it is heard of again.
        Send(trip, "SLOT", slot: 1, occupied: false, taskId: code);
        Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: true);
        Send(trip, "RETURNED", status: "IDLE");
        queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, "RECONNECTED"));
        await IdleAsync();

        var detail = (await oper.GetAsync($"/incidents/{alert}")).Body!;
        Assert.Equal(("human", "đang tới kiểm tra robot, không còn hàng phải giao tay"), (detail["phase"]!["key"]!.ToString(), detail["human"]!["doing"]!.ToString()));
        Assert.Empty(detail["remaining"]!.AsArray());
        Assert.Contains(detail["timeline"]!.AsArray(), entry => entry!["text"]!.ToString()
            == $"MED-01 có mạng lại, vẫn xử lý như robot hỏng. Trong lúc mất mạng robot đã giao {code} (cảm biến báo ngăn trống)");
        Assert.Equal((TripStatus.Completed, RobotState.Error), ((await TripAsync(trip.Id)).Status, (await RobotAsync("MED-01")).State));

        var done = await oper.PostAsync($"/incidents/{alert}/actions", new { action = "HUMAN_DONE", after = "MAINTENANCE" });
        Assert.Equal($"{name} đã kiểm tra MED-01, không còn hàng phải giao tay; MED-01 chuyển sang bảo trì", done.Body!["incident"]!["resolution"]!["text"]!.ToString());
        Assert.DoesNotContain(done.Body["incident"]!["timeline"]!.AsArray(), entry => entry!["text"]!.ToString().Contains("giao tay xong"));
        Assert.Equal("COMPLETED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
    }

    [Fact]
    public async Task An_order_back_in_the_queue_leaves_it_when_the_lost_robot_has_delivered_it()
    {
        var (trip, code) = await QueuedAgainAsync();
        Assert.Equal(200, (await oper.GetAsync("/plans/current")).Status); // drafted for MED-02

        Send(trip, "STOP_DONE", stop: 1, by: "SENSOR", tasks: [code], action: "PICKUP");
        Send(trip, "SLOT", slot: 1, occupied: false, taskId: code);
        for (var i = 0; i < 2; i++) Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: true); // QoS 1 may deliver twice
        await IdleAsync();

        Assert.Equal("COMPLETED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        Assert.Equal(trip.Id, await api.DbAsync(db => db.Missions.Where(mission => mission.MissionCode == code).Select(mission => mission.TripId).SingleAsync()));
        Assert.Equal(0, (int)(await oper.GetAsync("/tasks/queue")).Body!["stats"]!["waiting"]!);
        Assert.False(await api.DbAsync(db => db.DispatchPlans.AnyAsync(plan => plan.Status == DispatchPlanStatus.Draft)));
        Assert.Single(await FeedAsync(), $"MED-01 đã giao {code} trong lúc mất kết nối (cảm biến báo ngăn trống), đơn rời hàng chờ");
        Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync(value => value.Status != AlertStatus.Resolved)));
    }

    [Fact]
    public async Task Cargo_still_on_the_lost_robot_is_delivered_by_hand_instead_of_fetched_again()
    {
        var (trip, code) = await QueuedAgainAsync();
        await SentAsync("CANCEL", minutesAgo: 11); // too old to be repeated
        await HeardAgainAsync(trip, new RobotCompartmentMessage(1, false, null), new RobotCompartmentMessage(2, true, code));

        var alert = await OpenAsync("FAULT");
        Assert.Equal((IncidentAction.Human, IncidentCargoState.Onboard, trip.Id), (alert.SuggestedAction, alert.CargoState, alert.TripId));
        Assert.Equal($"Phát hiện: Robot báo lỗi · MED-01 có mạng lại sau khi chuyến {trip.TripCode} đã đóng, trong ngăn còn hàng của {code}: đơn rời hàng chờ, "
            + "lấy hàng trong robot giao tay (không xuất kho lần 2)", alert.Message);
        var mission = await api.DbAsync(db => db.Missions.AsNoTracking().SingleAsync(value => value.MissionCode == code));
        Assert.Equal((MissionStatus.InProgress, trip.Id, 2), (mission.Status, mission.TripId, mission.SlotNo));
        Assert.False(await api.DbAsync(db => db.DispatchPlans.AnyAsync(plan => plan.Status == DispatchPlanStatus.Draft)));
        Assert.Equal(2, await CommandCountAsync("CANCEL"));
        await HeardAgainAsync(trip, new RobotCompartmentMessage(2, true, code)); // once more: nothing new
        Assert.Equal((1, 2), (await CountAsync("FAULT", open: true), await CommandCountAsync("CANCEL")));

        var detail = (await oper.GetAsync($"/incidents/{alert.AlertCode}")).Body!;
        Assert.Equal(("B2", code), (detail["doc"]!["code"]!.ToString(), detail["remaining"]!.AsArray().Single()!["id"]!.ToString()));
        var name = detail["decision"]!["operators"]![0]!["name"]!.ToString();
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "ACCEPT", assignee = name })).Status);
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert.AlertCode}/actions", new { action = "HUMAN_DONE", after = "MAINTENANCE" })).Status);
        Assert.Equal("COMPLETED_BY_HUMAN", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        Assert.Equal(TripStatus.Aborted, (await TripAsync(trip.Id)).Status);
    }

    /// <summary>The broker keeps the CANCEL for a robot without a connection: it takes it before it reports, so its first state has cargo but no order.</summary>
    [Theory, InlineData("QUEUE"), InlineData("MED-02 runs it"), InlineData("MED-02 delivered it"), InlineData("CANCELLED")]
    public async Task Cargo_left_in_a_robot_that_was_cancelled_while_it_was_offline_is_not_forgotten(string mission)
    {
        var (trip, code) = await QueuedAgainAsync();
        if (mission.StartsWith("MED-02", StringComparison.Ordinal)) Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        if (mission == "MED-02 delivered it")
        {
            var second = await api.DbAsync(db => db.Trips.AsNoTracking().Include(value => value.Robot).OrderByDescending(value => value.CreatedAt).FirstAsync());
            foreach (var (stop, action) in new[] { (1, "PICKUP"), (2, "DELIVER") })
                queue.Enqueue(new RobotEventMessage("MED-02", DateTimeOffset.UtcNow, "STOP_DONE", second.TripCode, StopSeq: stop, By: "SENSOR", TaskIds: [code], Action: action));
            await IdleAsync();
            Assert.Equal("COMPLETED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        }
        if (mission == "CANCELLED") Assert.Equal(200, (await oper.PostAsync($"/tasks/{code}/cancel", new { reason = "Khoa không cần nữa" })).Status);
        var cancels = await CommandCountAsync("CANCEL");

        for (var i = 0; i < 2; i++) await HeardAgainAsync(null, new RobotCompartmentMessage(1, true, code));

        var alert = await OpenAsync("FAULT");
        Assert.Equal((1, cancels), (await CountAsync("FAULT"), await CommandCountAsync("CANCEL")));
        Assert.Contains(code, alert.Message);
        if (mission == "QUEUE") Assert.Equal((IncidentAction.Human, IncidentCargoState.Onboard, trip.Id), (alert.SuggestedAction, alert.CargoState, alert.TripId));
        else Assert.Equal((IncidentAction.Notify, true), (alert.SuggestedAction, alert.Message.EndsWith("lấy ra trả về kho để không giao hai lần", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Two_robots_with_the_same_cargo_are_reported_to_the_operator()
    {
        var (trip, code) = await QueuedAgainAsync();
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        Assert.Equal("MED-02", (await oper.GetAsync($"/tasks/{code}")).Text("robotId"));

        for (var i = 0; i < 2; i++) Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: true);
        await IdleAsync();
        var alert = await OpenAsync("FAULT");
        Assert.Equal(1, await CountAsync("FAULT"));
        Assert.Equal((IncidentAction.Notify, IncidentCargoState.None), (alert.SuggestedAction, alert.CargoState));
        Assert.EndsWith($"MED-01 vẫn chạy chuyến {trip.TripCode} trong lúc mất kết nối và đã giao {code}, trong khi MED-02 đang chạy lại: báo kho và khoa để không giao hai lần", alert.Message);
        // MED-02 keeps its trip, MED-01 stays where the Operator put it.
        Assert.Equal(("ASSIGNED", RobotState.OnTrip, RobotState.Maintenance), ((await oper.GetAsync($"/tasks/{code}")).Text("status"), (await RobotAsync("MED-02")).State, (await RobotAsync("MED-01")).State));

        await HeardAgainAsync(trip, new RobotCompartmentMessage(1, true, code));
        Assert.Equal(1, await CountAsync("FAULT"));
    }

    [Fact]
    public async Task A_robot_that_comes_back_on_its_open_trip_or_without_an_order_is_left_alone()
    {
        var (trip, code) = await StartedAsync();
        await HeardAgainAsync(trip, new RobotCompartmentMessage(1, true, code));
        var alert = await GivenUpAsync(trip, "ONBOARD", received: [code]);
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert}/actions", new { action = "ACCEPT" })).Status);
        var cancels = await CommandCountAsync("CANCEL");
        queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, "RECONNECTED"));
        await IdleAsync();
        Assert.Equal((0, 1, cancels), (await CountAsync("FAULT"), await api.DbAsync(db => db.Alerts.CountAsync()), await CommandCountAsync("CANCEL")));
    }

    /// <summary>The robot is lost and the Operator handles it as broken. Returns the incident.</summary>
    private async Task<string> GivenUpAsync(Trip trip, string cargo, IReadOnlyList<string>? received = null)
    {
        await ConnectAsync("MED-01", false);
        var raised = await api.ServiceAsync<IIncidentCommandService, IncidentCommandResult>(service => service.RaiseAsync(new RaiseIncidentRequest { Type = "DISCONNECTED", RobotId = trip.RobotId }));
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{raised.Code}/actions", new { action = "AS_FAULT", cargo, received })).Status);
        return raised.Code!;
    }

    /// <summary>MED-01 was lost before the pickup and no other robot was free: its order went back to the queue. MED-02 is free by now.</summary>
    private async Task<(Trip Trip, string Code)> QueuedAgainAsync()
    {
        var (trip, code) = await ReleasedAsync();
        await ConnectAsync("MED-02", false);
        var alert = await GivenUpAsync(trip, "PICKUP");
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{alert}/actions", new { action = "ACCEPT" })).Status);
        Assert.Equal((TripStatus.Aborted, "RESCHEDULED"), ((await TripAsync(trip.Id)).Status, (await oper.GetAsync($"/tasks/{code}")).Text("status")));
        await ConnectAsync("MED-02", true);
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        return (trip, code);
    }

    /// <summary>MED-01 reports again, still on the order of this trip, or standing without one.</summary>
    private async Task HeardAgainAsync(Trip? trip, params RobotCompartmentMessage[] compartments)
    {
        live.MarkOffline("MED-01");
        live.Accept(new RobotStateMessage("MED-01", DateTimeOffset.UtcNow, 1, 1, 0, 90, 0.5, trip is null ? "IDLE" : "MOVING", trip?.TripCode, Compartments: compartments), out _, out var derived);
        foreach (var item in derived.Where(item => item.Type == "RECONNECTED")) queue.Enqueue(item);
        Assert.Contains(derived, item => item.Type == "RECONNECTED" && item.OrderId == trip?.TripCode);
        await IdleAsync();
    }

    private Task<int> ConnectAsync(string robot, bool connected) => api.DbAsync(db => db.Robots.Where(value => value.RobotCode == robot)
        .ExecuteUpdateAsync(set => set.SetProperty(value => value.IsConnected, connected)));
    private Task<int> SentAsync(string command, int minutesAgo) => api.DbAsync(db => db.RobotCommandOutbox.Where(row => row.CommandType == command)
        .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RobotCommandOutboxStatus.Sent).SetProperty(row => row.SentAt, DateTime.UtcNow.AddMinutes(-minutesAgo))));
    private Task<int> CommandCountAsync(string command) => api.DbAsync(db => db.RobotCommandOutbox.CountAsync(row => row.CommandType == command && row.Robot.RobotCode == "MED-01"));

    [Fact]
    public async Task A_robot_free_after_its_last_stop_ends_the_trip_without_an_incident()
    {
        var (trip, code) = await StartedAsync();
        Send(trip, "ARRIVED", stop: 2);
        Send(trip, "STOP_DONE", stop: 2, by: "SENSOR", tasks: [code], action: "DELIVER", button: true);
        await WaitAsync(async () => (await oper.GetAsync($"/tasks/{code}")).Text("status") == "COMPLETED");
        var (clock, store, monitor) = await MonitorAsync(); // that the robot is back was never heard
        store.Accept(State("MED-01", clock), out _, out _);
        await monitor.TickAsync(default);
        clock.Offset += TimeSpan.FromSeconds(16);
        store.Accept(State("MED-01", clock), out _, out _);
        await monitor.TickAsync(default);
        await WaitAsync(async () => (await TripAsync(trip.Id)).Status == TripStatus.Completed);
        Assert.Equal(RobotState.Available, (await RobotAsync("MED-01")).State);
        Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync()));
    }

    [Fact]
    public async Task A_robot_whose_order_is_still_on_its_way_is_not_stalled()
    {
        var (trip, _) = await ReleasedAsync();
        var (clock, store, monitor) = await MonitorAsync();
        store.Accept(State("MED-01", clock), out _, out _);
        await monitor.TickAsync(default);
        foreach (var status in new[] { RobotCommandOutboxStatus.Pending, RobotCommandOutboxStatus.Sent })
        {
            await api.DbAsync(db => db.RobotCommandOutbox.Where(row => row.TripId == trip.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, status).SetProperty(row => row.SentAt, DateTime.UtcNow)));
            clock.Offset += TimeSpan.FromSeconds(16);
            store.Accept(State("MED-01", clock), out _, out _);
            await monitor.TickAsync(default);
            await IdleAsync();
            Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync()));
        }
    }

    // ---------- Timers of the backend: B5 and BROKER_DOWN ----------

    [Fact]
    public async Task B5_a_robot_silent_longer_than_the_timeout_raises_one_incident_that_closes_when_it_reports()
    {
        var (clock, store, monitor) = await MonitorAsync();
        store.Accept(State("MED-01", clock), out _, out _);
        clock.Offset += TimeSpan.FromSeconds(3.5);
        await monitor.TickAsync(default);
        Assert.Equal(0, await CountAsync("DISCONNECTED"));
        clock.Offset += TimeSpan.FromSeconds(1); // the limit is 4 s: the backend looks every second, so the alert is on the screen within 5 s (NFR-02)
        await monitor.TickAsync(default);
        await monitor.TickAsync(default);
        Assert.Equal(1, await CountAsync("DISCONNECTED"));
        Assert.False(store.Find("MED-01")!.IsConnected);
        Assert.Equal(1, await api.DbAsync(db => db.Alerts.CountAsync())); // MED-02 never reported since the start: nothing

        store.Accept(State("MED-01", clock), out _, out var back);
        Assert.Contains(back, item => item.Type == "RECONNECTED");
        var robot = await RobotAsync("MED-01");
        await api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.RobotReconnectedAsync(robot.Id); return true; });
        Assert.Equal(0, await CountAsync("DISCONNECTED", open: true));

        // The last will marks the robot offline at once; the incident still waits for the timeout.
        store.MarkOffline("MED-01");
        await monitor.TickAsync(default);
        Assert.Equal(1, await CountAsync("DISCONNECTED"));
        clock.Offset += TimeSpan.FromSeconds(6);
        await monitor.TickAsync(default);
        Assert.Equal(2, await CountAsync("DISCONNECTED"));
    }

    [Fact]
    public async Task B5_a_robot_that_reports_again_while_its_incident_is_written_does_not_leave_it_open()
    {
        // After a freeze of the host every robot is late at once; one of them reports again while its DISCONNECTED is being written,
        // so its RECONNECTED found nothing to close. The incident must not stay open while the robot is connected.
        var clock = new TestClock();
        var store = new RobotLiveStore(clock);
        store.SetRobots(await RobotsAsync());
        var scopes = new ArmedScopes(api.Services.GetRequiredService<IServiceScopeFactory>());
        var monitor = new RobotConnectionMonitor(scopes, store, api.Services.GetRequiredService<RobotLivePublisher>(), queue,
            Options.Create(new MqttOptions { Enabled = true }), NullLogger<RobotConnectionMonitor>.Instance);
        store.Accept(State("MED-01", clock), out _, out _);
        await monitor.TickAsync(default);
        clock.Offset += TimeSpan.FromSeconds(6);
        scopes.Arm(() => store.Accept(State("MED-01", clock), out _, out _));
        await monitor.TickAsync(default);

        Assert.True(scopes.Fired);
        Assert.True(store.Find("MED-01")!.IsConnected);
        Assert.Equal(1, await CountAsync("DISCONNECTED"));
        Assert.Equal(0, await CountAsync("DISCONNECTED", open: true));
    }

    /// <summary>Runs an action once, just before the next scope is made: here, while the monitor writes the incident.</summary>
    private sealed class ArmedScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private Action? armed;
        public bool Fired { get; private set; }
        public void Arm(Action action) => armed = action;
        public IServiceScope CreateScope()
        {
            if (armed is { } action) { armed = null; action(); Fired = true; }
            return inner.CreateScope();
        }
    }

    [Fact]
    public async Task BROKER_DOWN_is_one_incident_instead_of_one_per_robot()
    {
        var (clock, store, monitor) = await MonitorAsync();
        store.Accept(State("MED-01", clock), out _, out _);
        store.Accept(State("MED-02", clock), out _, out _);
        store.BrokerLost();
        clock.Offset += TimeSpan.FromSeconds(3);
        await monitor.TickAsync(default);
        Assert.Equal(0, await api.DbAsync(db => db.Alerts.CountAsync()));
        clock.Offset += TimeSpan.FromSeconds(3);
        await monitor.TickAsync(default);
        clock.Offset += TimeSpan.FromSeconds(10);
        await monitor.TickAsync(default);
        var alert = await api.DbAsync(db => db.Alerts.SingleAsync());
        Assert.Equal(("BROKER_DOWN", IncidentAction.BrokerUp, AlertCategory.System), (alert.AlertType, alert.SuggestedAction, alert.Category));
        Assert.False(store.Find("MED-01")!.IsConnected || store.Find("MED-02")!.IsConnected);

        // Back, then lost again while the first one is open: still one.
        store.BrokerBack();
        store.BrokerLost();
        clock.Offset += TimeSpan.FromSeconds(6);
        await monitor.TickAsync(default);
        Assert.Equal(1, await api.DbAsync(db => db.Alerts.CountAsync()));
        // After the broker is back the robots get a full window to report.
        store.BrokerBack();
        clock.Offset += TimeSpan.FromSeconds(3);
        await monitor.TickAsync(default);
        Assert.Equal(0, await CountAsync("DISCONNECTED"));
    }

    [Fact]
    public async Task A_robot_charging_on_its_own_is_not_ready_for_planning()
    {
        var robot = await RobotAsync("MED-01");
        Assert.True(await api.ServiceAsync<IChargingSessionService, bool>(service => service.StartBySelfAsync(robot.Id, DateTime.UtcNow)));
        Assert.False(await api.ServiceAsync<IChargingSessionService, bool>(service => service.StartBySelfAsync(robot.Id, DateTime.UtcNow)));
        await AddAsync();
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        var plan = (await oper.GetAsync("/plans/current")).Body!;
        var robots = plan["trips"]!.AsArray().Select(item => item!["robotId"]!.ToString()).ToList();
        Assert.NotEmpty(robots);
        Assert.DoesNotContain("MED-01", robots);
    }

    // ---------- Helpers ----------

    private async Task<IReadOnlyList<RobotListItemResponse>> RobotsAsync() =>
        (await api.ServiceAsync<IRobotService, RobotListResult>(service => service.GetRobotsAsync(new RobotListQuery(), null))).Response!;

    private Task<Robot> RobotAsync(string code) => api.DbAsync(db => db.Robots.SingleAsync(value => value.RobotCode == code));

    private async Task<string> AddAsync()
    {
        var created = await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    private async Task<Trip> ReleaseAsync()
    {
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        return await api.DbAsync(db => db.Trips.Include(trip => trip.Missions).OrderByDescending(trip => trip.CreatedAt).FirstAsync());
    }

    private async Task<(Trip Trip, string Code)> ReleasedAsync()
    {
        var code = await AddAsync();
        return (await ReleaseAsync(), code);
    }

    /// <summary>Released and loaded: the robot is on its way to the department (stop 2).</summary>
    private async Task<(Trip Trip, string Code)> StartedAsync()
    {
        var (trip, code) = await ReleasedAsync();
        Send(trip, "STARTED");
        Send(trip, "ARRIVED", stop: 1);
        Send(trip, "SLOT", slot: 1, occupied: true, taskId: code);
        Send(trip, "STOP_DONE", stop: 1, by: "SENSOR", tasks: [code], action: "PICKUP");
        await WaitAsync(async () => (await oper.GetAsync($"/tasks/{code}")).Text("status") == "IN_PROGRESS");
        return (trip, code);
    }

    private void Send(Trip trip, string type, int? stop = null, string? by = null, IReadOnlyList<string>? tasks = null, string? action = null,
        int? slot = null, bool? occupied = null, string? taskId = null, int? battery = null, string? error = null, string? status = null, bool? button = null) =>
        queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, type, trip.TripCode, stop, by, action, tasks, slot, occupied, taskId, battery, error,
            Status: status, Button: button));

    private static List<RobotEventMessage> Faulted(string error)
    {
        var clock = new TestClock();
        var store = new RobotLiveStore(clock);
        store.SetRobots([new RobotListItemResponse { Id = Guid.NewGuid(), RobotCode = "MED-01", Type = "MED_CART", TypeName = "Xe thuốc", Floor = "F2", FloorName = "F2", State = "ON_TRIP", IsConnected = true, Battery = 90 }]);
        store.Accept(State("MED-01", clock) with { Status = "MOVING", OrderId = "CH-1" }, out _, out _);
        store.Accept(State("MED-01", clock) with { Status = "ERROR", OrderId = "CH-1", Error = error }, out _, out var derived);
        return derived.Where(item => item.Type == "FAULTED").ToList();
    }

    private static RobotStateMessage State(string code, TestClock clock) => new(code, clock.GetUtcNow(), 1, 1, 0, 90, 0, "IDLE");

    private async Task<(TestClock Clock, RobotLiveStore Store, RobotConnectionMonitor Monitor)> MonitorAsync()
    {
        var clock = new TestClock();
        var store = new RobotLiveStore(clock);
        store.SetRobots(await RobotsAsync());
        var monitor = new RobotConnectionMonitor(api.Services.GetRequiredService<IServiceScopeFactory>(), store, api.Services.GetRequiredService<RobotLivePublisher>(), queue,
            Options.Create(new MqttOptions { Enabled = true }), NullLogger<RobotConnectionMonitor>.Instance);
        return (clock, store, monitor);
    }

    private async Task AdvanceAsync(int seconds)
    {
        api.Clock.Offset += TimeSpan.FromSeconds(seconds);
        await api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.AdvanceSelfFixAsync(); return true; });
    }

    private Task<Trip> TripAsync(Guid id) => api.DbAsync(db => db.Trips.AsNoTracking().SingleAsync(value => value.Id == id));

    private Task<int> CountAsync(string type, bool open = false) =>
        api.DbAsync(db => db.Alerts.CountAsync(value => value.AlertType == type && (!open || value.Status != AlertStatus.Resolved)));

    private async Task<Alert> OpenAsync(string type) => await WaitAsync(() =>
        api.DbAsync(db => db.Alerts.AsNoTracking().Where(value => value.AlertType == type && value.Status != AlertStatus.Resolved).OrderByDescending(value => value.CreatedAt).FirstOrDefaultAsync()));

    private async Task<Alert> ClosedAsync(Guid id) => await WaitAsync(() =>
        api.DbAsync(db => db.Alerts.AsNoTracking().Where(value => value.Id == id && value.Status == AlertStatus.Resolved).FirstOrDefaultAsync()));

    private async Task<List<string>> FeedAsync() =>
        (await oper.GetAsync("/events")).Body!["items"]!.AsArray().Select(line => line!["text"]!.ToString()).ToList();

    /// <summary>Waits until the worker has taken every event queued so far.</summary>
    private async Task IdleAsync()
    {
        var marker = Guid.NewGuid().ToString();
        queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, "COMMAND_DONE", Command: "TEST", CommandId: marker));
        await Task.Delay(TimeSpan.FromSeconds(1));
        await WaitAsync(() => Task.FromResult(!queue.Reader.TryPeek(out _)));
    }

    private static async Task WaitAsync(Func<Task<bool>> probe, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await probe())
        {
            if (DateTime.UtcNow > until) Assert.Fail("timed out");
            await Task.Delay(100);
        }
    }

    private static async Task<T> WaitAsync<T>(Func<Task<T?>> probe, int seconds = 20) where T : class
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            if (await probe() is { } value) return value;
            if (DateTime.UtcNow > until) Assert.Fail("timed out");
            await Task.Delay(100);
        }
    }
}
