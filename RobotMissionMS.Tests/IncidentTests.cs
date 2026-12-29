using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Incidents of docs/03 handled like engine.js: phases, proposals and the effect of every action (POST /incidents/{id}/actions).</summary>
[Collection("api")]
public sealed class IncidentTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<Trip> DispatchAsync()
    {
        var created = await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" });
        Assert.Equal(201, created.Status);
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        return await api.DbAsync(db => db.Trips.Include(trip => trip.Robot).Include(trip => trip.Missions).OrderByDescending(trip => trip.CreatedAt).FirstAsync());
    }

    private async Task ApplyAsync(Trip trip, TripExecutionEventType type, int? stop = null, Guid? mission = null) =>
        Assert.True((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service =>
            service.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, DateTimeOffset.UtcNow, stop, mission)))).IsSuccess, type.ToString());

    /// <summary>The trip has left the pickup and the robot stands at the department.</summary>
    private async Task AtDepartmentAsync(Trip trip)
    {
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
    }

    private async Task<string> RaiseAsync(RaiseIncidentRequest request)
    {
        var result = await api.ServiceAsync<IIncidentCommandService, IncidentCommandResult>(service => service.RaiseAsync(request));
        Assert.True(result.IsSuccess, result.Error.ToString());
        return result.Code!;
    }

    private Task<Guid> RobotIdAsync(string code) => api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == code).Select(robot => robot.Id).SingleAsync());
    private Task<Robot> RobotAsync(string code) => api.DbAsync(db => db.Robots.AsNoTracking().SingleAsync(robot => robot.RobotCode == code));
    private Task<Mission> MissionAsync(Guid id) => api.DbAsync(db => db.Missions.AsNoTracking().SingleAsync(mission => mission.Id == id));
    private Task<Alert> AlertAsync(string code) => api.DbAsync(db => db.Alerts.AsNoTracking().SingleAsync(alert => alert.AlertCode == code));
    /// <summary>Commands of the command topic sent to the robot, oldest first.</summary>
    private Task<List<string>> CommandsAsync(string robot) => api.DbAsync(db => db.RobotCommandOutbox.Where(command => command.Robot.RobotCode == robot && command.CommandType != "DISPATCH_TRIP")
        .OrderBy(command => command.NextAttemptAt).Select(command => command.CommandType).ToListAsync());
    private async Task<JsonNode> DetailAsync(string code) => (await oper.GetAsync($"/incidents/{code}")).Body!;
    private Task<ApiReply> ActAsync(string code, object body) => oper.PostAsync($"/incidents/{code}/actions", body);
    private static string Cargo(JsonNode detail) => string.Concat(detail["cargoNote"]!.AsArray().Select(part => part!["text"]!.ToString()));
    /// <summary>Puts the robot in the middle of a room, or half a metre outside its lower edge, where the corridor runs or another room is farther.</summary>
    private Task<int> StandAsync(Guid robotId, string room, bool inside) => api.DbAsync(async db =>
    {
        var at = await db.Locations.Where(location => location.Code == room).Select(location => new { X = location.RectX!.Value, Y = location.RectY!.Value, W = location.RectW!.Value, H = location.RectH!.Value }).SingleAsync();
        var (x, y) = (at.X + at.W / 2, inside ? at.Y + at.H / 2 : at.Y - 0.5);
        return await db.Robots.Where(robot => robot.Id == robotId).ExecuteUpdateAsync(set => set.SetProperty(robot => robot.CurrentX, x).SetProperty(robot => robot.CurrentY, y));
    });
    private static List<string> Texts(JsonNode detail) => detail["timeline"]!.AsArray().Select(entry => entry!["text"]!.ToString()).ToList();

    [Fact]
    public async Task B2_proposes_a_person_who_needs_a_name_and_the_delivery_by_hand_ends_in_maintenance()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        // It broke down in the corridor, half a metre in front of the intensive care unit.
        await StandAsync(trip.RobotId, "F2-ICU", inside: false);
        var place = $" {trip.Robot.RobotCode} đang ở gần Hồi sức tích cực.";
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true });

        var detail = await DetailAsync(code);
        Assert.Equal(("B2", "decide", "Chờ Operator", "crit"), (detail["doc"]!["code"]!.ToString(), detail["phase"]!["key"]!.ToString(), detail["phase"]!["label"]!.ToString(), detail["severity"]!["key"]!.ToString()));
        Assert.Equal(("HUMAN", "Cử Operator đến giao tay"), (detail["decision"]!["proposal"]!["action"]!.ToString(), detail["decision"]!["proposal"]!["label"]!.ToString()));
        Assert.Empty(detail["decision"]!["options"]!.AsArray());
        Assert.Equal($"Hàng đã lên robot. Robot đã lấy hàng ở Phòng thuốc, hàng đang nằm trong robot {trip.Robot.RobotCode}.", Cargo(detail)[..^place.Length]);
        Assert.EndsWith(place, Cargo(detail));
        Assert.Equal(["Phát hiện: Robot báo lỗi (Nghiêm trọng), tạo cảnh báo", "Policy đề xuất: Cử Operator đến giao tay"], Texts(detail));
        Assert.Equal(RobotState.Error, (await RobotAsync(trip.Robot.RobotCode)).State);
        Assert.Equal(["STOP"], await CommandsAsync(trip.Robot.RobotCode));

        (await ActAsync(code, new { action = "ACCEPT" })).IsProblem(400, "VALIDATION", "Chọn Operator được cử");
        (await ActAsync(code, new { action = "HUMAN_DONE", after = "MAINTENANCE" })).IsProblem(409, "ACTION_NOT_ALLOWED", "Sự cố không ở bước giao tay");
        var name = detail["decision"]!["operators"]![0]!["name"]!.ToString();
        var sent = await ActAsync(code, new { action = "ACCEPT", assignee = name });
        Assert.StartsWith($"{code} · {trip.Robot.RobotCode}: cử {name} tới chỗ robot",
            await api.DbAsync(db => db.ActivityLogs.Where(log => log.Action == "INCIDENT_HUMAN_SENT").Select(log => log.DisplayText).SingleAsync()));
        Assert.Equal(200, sent.Status);
        Assert.Equal(("human", name), (sent.Body!["incident"]!["phase"]!["key"]!.ToString(), sent.Body["incident"]!["human"]!["name"]!.ToString()));
        Assert.Equal("MAINTENANCE", sent.Body["incident"]!["human"]!["confirm"]!["after"]!.ToString());
        Assert.Equal($"Đã cử {name} tới xử lý {code}", sent.Body["messages"]![0]!["message"]!.ToString());
        (await ActAsync(code, new { action = "ACCEPT" })).IsProblem(409, "ACTION_NOT_ALLOWED", "Sự cố này không chờ Operator quyết định");
        (await ActAsync(code, new { action = "HUMAN_DONE", after = "LATER" })).IsProblem(400, "VALIDATION");

        var done = await ActAsync(code, new { action = "HUMAN_DONE", after = "MAINTENANCE" });
        Assert.Equal(200, done.Status);
        Assert.Equal("done", done.Body!["incident"]!["phase"]!["key"]!.ToString());
        Assert.StartsWith($"{name} đã giao tay 1 điểm (COMPLETED_BY_HUMAN)", done.Body["incident"]!["resolution"]!["text"]!.ToString());
        Assert.Contains("Trần Thị Mai xác nhận đã giao tay xong; robot chuyển sang bảo trì", Texts(done.Body["incident"]!));
        Assert.DoesNotContain(place, Cargo(done.Body["incident"]!));
        Assert.Equal(MissionStatus.CompletedByHuman, (await MissionAsync(trip.Missions.Single().Id)).Status);
        Assert.Equal("1/1 hoàn thành · 1 người giao tay", (await oper.GetAsync("/plans")).Body!["items"]![0]!["result"]!.ToString());
        Assert.Equal(TripStatus.Aborted, await api.DbAsync(db => db.Trips.Where(value => value.Id == trip.Id).Select(value => value.Status).SingleAsync()));
        Assert.Equal(RobotState.Maintenance, (await RobotAsync(trip.Robot.RobotCode)).State);
        Assert.Equal(["STOP", "CANCEL"], await CommandsAsync(trip.Robot.RobotCode));
        (await ActAsync(code, new { action = "NOTIFY" })).IsProblem(409, "ACTION_NOT_ALLOWED", "Sự cố này đã được xử lý");
        Assert.Equal(1, (int)(await oper.GetAsync("/incidents/stats")).Body!["deliveredByHuman"]!);
    }

    [Fact]
    public async Task Only_an_operator_of_the_incident_floor_can_be_sent()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true });

        var names = (await DetailAsync(code))["decision"]!["operators"]!.AsArray().Select(user => user!["name"]!.ToString()).ToList();
        Assert.Contains("Trần Thị Mai", names);
        Assert.DoesNotContain("Phạm Văn Khoa", names);
        (await ActAsync(code, new { action = "HUMAN", assignee = "Phạm Văn Khoa" })).IsProblem(400, "VALIDATION", "Chỉ cử được Operator cùng tầng với sự cố");
        (await ActAsync(code, new { action = "HUMAN", assignee = "Không Có Ai" })).IsProblem(400, "VALIDATION", "Chọn Operator được cử");
        Assert.Equal("decide", (await DetailAsync(code))["phase"]!["key"]!.ToString());
        Assert.Null((await AlertAsync(code)).AssignedToUserId);
    }

    [Fact]
    public async Task A_robot_emptied_after_it_broke_down_has_nothing_left_to_deliver_by_hand()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        await StandAsync(trip.RobotId, "F2-ICU", inside: true);
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true });
        // The nurse takes the goods out of the robot that stands there.
        await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, 2, trip.Missions.Single().Id);

        var detail = await DetailAsync(code);
        Assert.Equal($"Robot không chở hàng (không còn điểm giao nào). {trip.Robot.RobotCode} đang ở Hồi sức tích cực.", Cargo(detail));
        Assert.StartsWith("Robot không còn hàng phải lấy ra.", detail["decision"]!["why"]!.ToString());
        var name = detail["decision"]!["operators"]![0]!["name"]!.ToString();
        var sent = (await ActAsync(code, new { action = "ACCEPT", assignee = name })).Body!["incident"]!;
        Assert.Contains($"Trần Thị Mai cử {name} tới kiểm tra robot, không còn hàng phải giao tay", Texts(sent));
        Assert.Equal(("đang tới kiểm tra robot, không còn hàng phải giao tay", "Đã kiểm tra, không còn hàng phải giao, robot đi bảo trì"),
            (sent["human"]!["doing"]!.ToString(), sent["human"]!["confirm"]!["label"]!.ToString()));
        Assert.Null(sent["human"]!["confirm"]!["hint"]);

        var done = (await ActAsync(code, new { action = "HUMAN_DONE", after = "MAINTENANCE" })).Body!["incident"]!;
        Assert.Contains("Trần Thị Mai xác nhận đã kiểm tra, không còn hàng phải giao; robot chuyển sang bảo trì", Texts(done));
        Assert.Equal(MissionStatus.Completed, (await MissionAsync(trip.Missions.Single().Id)).Status);
    }

    [Fact]
    public async Task Human_done_with_charge_sends_the_robot_to_charge()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "LOW_BATTERY", RobotId = trip.RobotId, AsFault = true, RobotError = true });
        Assert.Equal("B6 → B2", (await DetailAsync(code))["doc"]!["code"]!.ToString());
        var name = (await DetailAsync(code))["decision"]!["operators"]![0]!["name"]!.ToString();
        Assert.Equal(200, (await ActAsync(code, new { action = "HUMAN", assignee = name })).Status);
        Assert.Equal("CHARGE", (await DetailAsync(code))["human"]!["confirm"]!["after"]!.ToString());
        Assert.Equal(200, (await ActAsync(code, new { action = "HUMAN_DONE", after = "CHARGE" })).Status);
        Assert.Equal(RobotState.Charging, (await RobotAsync(trip.Robot.RobotCode)).State);
        Assert.True(await api.DbAsync(db => db.ChargingSessions.AnyAsync(session => session.RobotId == trip.RobotId && session.Status == ChargingSessionStatus.Queued)));
        // CANCEL stops the trip, then CHARGE sends the robot to its station (contracts/mqtt.md v0.9).
        Assert.Equal(["CANCEL", "CHARGE"], (await CommandsAsync(trip.Robot.RobotCode)).TakeLast(2));

        // On its way the robot is IDLE (after CANCEL) or RETURNING: still CHARGING in the database, not free with a low battery.
        foreach (var status in new[] { "IDLE", "ERROR", "RETURNING" })
        {
            await FollowAsync(trip.RobotId, status, 9);
            Assert.Equal(ChargingSessionStatus.Queued, await SessionAsync(trip.RobotId));
            Assert.Equal(RobotState.Charging, (await RobotAsync(trip.Robot.RobotCode)).State);
        }
        await FollowAsync(trip.RobotId, "CHARGING", 9);
        Assert.Equal(ChargingSessionStatus.Charging, await SessionAsync(trip.RobotId));
        await FollowAsync(trip.RobotId, "IDLE", 95);
        Assert.Equal(ChargingSessionStatus.Completed, await SessionAsync(trip.RobotId));
        Assert.Equal(RobotState.Available, (await RobotAsync(trip.Robot.RobotCode)).State);
    }

    [Fact]
    public async Task The_charge_button_sends_charge_to_the_robot()
    {
        var robot = await RobotAsync("SUP-01");
        Assert.Equal(200, (await oper.PostAsync("/robots/SUP-01/charge")).Status);
        Assert.Equal(["CHARGE"], await CommandsAsync("SUP-01"));
        Assert.Equal(RobotState.Charging, (await RobotAsync("SUP-01")).State);
        await FollowAsync(robot.Id, "IDLE", 90);
        Assert.Equal(ChargingSessionStatus.Queued, await SessionAsync(robot.Id));
    }

    private Task<bool> FollowAsync(Guid robotId, string status, int battery) =>
        api.ServiceAsync<RobotMissionMS.Business.Features.ChargingSessions.Services.IChargingSessionService, bool>(service => service.FollowRobotAsync(robotId, status, battery, DateTime.UtcNow));

    private Task<ChargingSessionStatus> SessionAsync(Guid robotId) =>
        api.DbAsync(db => db.ChargingSessions.Where(session => session.RobotId == robotId).OrderByDescending(session => session.QueuedAt).Select(session => session.Status).FirstAsync());

    [Fact]
    public async Task B1_with_a_free_robot_is_handed_over_by_the_system()
    {
        var trip = await DispatchAsync();
        var spare = trip.Robot.RobotCode == "MED-01" ? "MED-02" : "MED-01";
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true });

        var detail = await DetailAsync(code);
        Assert.Equal(("B1", "done", "Hệ thống"), (detail["doc"]!["code"]!.ToString(), detail["phase"]!["key"]!.ToString(), detail["resolution"]!["by"]!.ToString()));
        Assert.Contains("B1: còn robot cùng loại rảnh, hệ thống tự giao cả chuyến cho robot đó, chạy lại từ điểm lấy", Texts(detail));
        Assert.StartsWith($"Giao lại cả chuyến (1 điểm) cho {spare}, robot thay thế lấy lại hàng ở Phòng thuốc", detail["resolution"]!["text"]!.ToString());

        var mission = await MissionAsync(trip.Missions.Single().Id);
        var replacement = await api.DbAsync(db => db.Trips.Include(value => value.Robot).Include(value => value.TripStops).SingleAsync(value => value.Id == mission.TripId));
        Assert.Equal((spare, TripKind.Reassign, trip.Id, MissionStatus.Assigned, 1), (replacement.Robot.RobotCode, replacement.Kind, replacement.ReplacesTripId, mission.Status, mission.SlotNo));
        Assert.Equal([TripStopAction.Pickup, TripStopAction.Drop], replacement.TripStops.OrderBy(stop => stop.Seq).Select(stop => stop.Action).ToList());
        Assert.True(await api.DbAsync(db => db.RobotCommandOutbox.AnyAsync(command => command.TripId == replacement.Id && command.CommandType == "DISPATCH_TRIP"
            && command.Topic == $"rmms/v1/{spare}/order")));
        Assert.Equal(TripStatus.Aborted, await api.DbAsync(db => db.Trips.Where(value => value.Id == trip.Id).Select(value => value.Status).SingleAsync()));
        Assert.Equal((RobotState.Maintenance, RobotState.OnTrip), ((await RobotAsync(trip.Robot.RobotCode)).State, (await RobotAsync(spare)).State));
        Assert.Equal(["STOP", "CANCEL"], await CommandsAsync(trip.Robot.RobotCode));
    }

    [Fact]
    public async Task B1_a_free_robot_whose_battery_does_not_last_for_the_trip_is_not_given_it()
    {
        var trip = await DispatchAsync();
        // 20 % is the dispatch minimum, but this short trip and the way home need 21 %.
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode != trip.Robot.RobotCode).ExecuteUpdateAsync(set => set.SetProperty(robot => robot.Battery, 20)));
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true });
        var detail = await DetailAsync(code);
        Assert.Equal(("REQUEUE", "decide"), (detail["decision"]!["proposal"]!["action"]!.ToString(), detail["phase"]!["key"]!.ToString()));
        Assert.Equal(1, await api.DbAsync(db => db.Trips.CountAsync()));
    }

    [Fact]
    public async Task B1_without_a_free_robot_goes_back_to_the_queue_with_a_new_draft()
    {
        var trip = await DispatchAsync();
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true, IgnoreSpare = true });
        var detail = await DetailAsync(code);
        Assert.Equal(("REQUEUE", "decide", "Hàng còn ở điểm lấy hàng"), (detail["decision"]!["proposal"]!["action"]!.ToString(), detail["phase"]!["key"]!.ToString(), detail["cargoNote"]![0]!["text"]!.ToString()));
        Assert.Equal(["HUMAN"], detail["decision"]!["options"]!.AsArray().Select(option => option!["action"]!.ToString()).ToList());
        (await ActAsync(code, new { action = "GO_ON" })).IsProblem(409, "ACTION_NOT_ALLOWED", "Cách xử lý không hợp lệ cho sự cố này");

        Assert.Equal(200, (await ActAsync(code, new { action = "ACCEPT" })).Status);
        var mission = await MissionAsync(trip.Missions.Single().Id);
        Assert.Equal((MissionStatus.Rescheduled, MissionPriority.High, (Guid?)null), (mission.Status, mission.Priority, mission.TripId));
        Assert.Equal(RobotState.Maintenance, (await RobotAsync(trip.Robot.RobotCode)).State);
        Assert.Contains("Hệ thống tự soạn kế hoạch cho các đơn vừa trả về, chờ Operator phát lệnh", Texts(await DetailAsync(code)));
        Assert.Equal("Tự soạn vì có đơn được trả về", (await oper.GetAsync("/plans/current")).Text("why"));
    }

    [Fact]
    public async Task Missions_sent_back_come_into_the_draft_that_waits()
    {
        var trip = await DispatchAsync();
        Assert.Equal(201, (await oper.PostAsync("/requests", new { department = "F2-WARD-A", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" })).Status);
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true, IgnoreSpare = true });
        Assert.Equal(200, (await ActAsync(code, new { action = "ACCEPT" })).Status);
        var plan = await oper.GetAsync("/plans/current");
        Assert.Equal("Tự soạn vì có đơn được trả về", plan.Text("why"));
        Assert.Contains((await MissionAsync(trip.Missions.Single().Id)).MissionCode, plan.Body!["trips"]!.ToJsonString());
        Assert.Contains("Hệ thống tự soạn kế hoạch cho các đơn vừa trả về, chờ Operator phát lệnh", Texts(await DetailAsync(code)));
    }

    [Fact]
    public async Task Wait_conn_keeps_the_incident_open_until_the_robot_reports_again()
    {
        var trip = await DispatchAsync();
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "DISCONNECTED", RobotId = trip.RobotId });
        var detail = await DetailAsync(code);
        Assert.Equal(("WAIT_CONN", "B5"), (detail["decision"]!["proposal"]!["action"]!.ToString(), detail["doc"]!["code"]!.ToString()));
        Assert.Equal(4, (int)detail["disconnectTimeout"]!);

        var waiting = await ActAsync(code, new { action = "ACCEPT" });
        Assert.Equal(("decide", "Robot kết nối lại thì sự cố tự đóng"), (waiting.Body!["incident"]!["phase"]!["key"]!.ToString(), waiting.Body["messages"]![0]!["message"]!.ToString()));
        Assert.Equal(AlertStatus.Open, (await AlertAsync(code)).Status);

        await api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.RobotReconnectedAsync(trip.RobotId); return true; });
        var closed = await DetailAsync(code);
        Assert.Equal(("done", "Robot kết nối lại, tiếp tục chuyến", "Hệ thống"), (closed["phase"]!["key"]!.ToString(), closed["resolution"]!["text"]!.ToString(), closed["resolution"]!["by"]!.ToString()));
        Assert.Equal("Robot kết nối lại, tự đóng sự cố", Texts(closed).Last());
        Assert.Equal(TripStatus.Dispatched, await api.DbAsync(db => db.Trips.Where(value => value.Id == trip.Id).Select(value => value.Status).SingleAsync()));
    }

    [Fact]
    public async Task As_fault_turns_a_lost_robot_into_b1_and_a_free_robot_takes_the_trip()
    {
        var trip = await DispatchAsync();
        var spare = trip.Robot.RobotCode == "MED-01" ? "MED-02" : "MED-01";
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == spare).ExecuteUpdateAsync(set => set.SetProperty(robot => robot.IsConnected, false)));
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "DISCONNECTED", RobotId = trip.RobotId });
        Assert.Equal(["AS_FAULT"], (await DetailAsync(code))["decision"]!["options"]!.AsArray().Select(option => option!["action"]!.ToString()).ToList());

        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == spare).ExecuteUpdateAsync(set => set.SetProperty(robot => robot.IsConnected, true)));
        var reply = await ActAsync(code, new { action = "AS_FAULT" });
        Assert.Equal(200, reply.Status);
        var detail = reply.Body!["incident"]!;
        Assert.Equal(("B5 → B1", "done"), (detail["doc"]!["code"]!.ToString(), detail["phase"]!["key"]!.ToString()));
        Assert.Contains("Trần Thị Mai chọn xử lý như robot hỏng (B1: hàng còn ở điểm lấy)", Texts(detail));
        Assert.Equal(spare, (await api.DbAsync(db => db.Missions.Include(mission => mission.Trip!).ThenInclude(value => value.Robot)
            .SingleAsync(mission => mission.Id == trip.Missions.First().Id))).Trip!.Robot.RobotCode);

        // A robot handled as broken stays with the Operator when it reports again.
        await api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.RobotReconnectedAsync(trip.RobotId); return true; });
        Assert.Equal(RobotState.Maintenance, (await RobotAsync(trip.Robot.RobotCode)).State);
    }

    [Fact]
    public async Task A_lost_robot_handled_as_broken_stays_open_when_it_reports_again()
    {
        var trip = await DispatchAsync();
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode != trip.Robot.RobotCode).ExecuteUpdateAsync(set => set.SetProperty(robot => robot.IsConnected, false)));
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "DISCONNECTED", RobotId = trip.RobotId });
        Assert.Equal(200, (await ActAsync(code, new { action = "AS_FAULT" })).Status);
        Assert.Equal(("decide", "REQUEUE"), ((await DetailAsync(code))["phase"]!["key"]!.ToString(), (await DetailAsync(code))["decision"]!["proposal"]!["action"]!.ToString()));

        await api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.RobotReconnectedAsync(trip.RobotId); return true; });
        Assert.Equal(AlertStatus.Open, (await AlertAsync(code)).Status);
    }

    // ---------- B5 handled as broken: the robot may have gone on, so the Operator says where the cargo is ----------

    [Fact]
    public async Task A_lost_robot_is_handled_as_broken_only_with_the_place_of_its_cargo()
    {
        var (trip, code) = await LostAsync(loaded: false);
        var missions = trip.Missions.Select(mission => mission.MissionCode).Order().ToList();
        var detail = await DetailAsync(code);
        var check = detail["decision"]!["cargoCheck"]!;
        Assert.Equal(("Phòng thuốc", true), (check["pickupName"]!.ToString(), (bool)check["canBeAtPickup"]!));
        Assert.Equal(missions, check["tasks"]!.AsArray().Select(task => task!["id"]!.ToString()).Order());
        Assert.Equal("Hồi sức tích cực", check["tasks"]!.AsArray().Single(task => task!["id"]!.ToString() == Of(trip, "F2-ICU").MissionCode)!["departmentName"]!.ToString());
        Assert.StartsWith("Theo tin cuối cùng của robot: ", string.Concat(detail["cargoNote"]!.AsArray().Select(part => part!["text"]!.ToString())));

        (await ActAsync(code, new { action = "AS_FAULT" })).IsProblem(400, "VALIDATION", "Hệ thống không có tin mới từ robot: chọn hàng đang ở đâu trước khi xử lý như robot hỏng");
        (await ActAsync(code, new { action = "AS_FAULT", cargo = "ROUTE" })).IsProblem(400, "VALIDATION");
        (await ActAsync(code, new { action = "AS_FAULT", cargo = "PICKUP", received = missions })).IsProblem(400, "VALIDATION");
        (await ActAsync(code, new { action = "AS_FAULT", cargo = "ONBOARD", received = new[] { "NV-9999" } })).IsProblem(400, "VALIDATION");
        Assert.Empty(await CommandsAsync(trip.Robot.RobotCode));
        Assert.Equal(MissionStatus.Assigned, (await MissionAsync(trip.Missions.First().Id)).Status);

        var reply = await ActAsync(code, new { action = "AS_FAULT", cargo = "PICKUP" });
        Assert.Equal(200, reply.Status);
        detail = reply.Body!["incident"]!;
        Assert.Equal(("B5 → B1", "REQUEUE"), (detail["doc"]!["code"]!.ToString(), detail["decision"]!["proposal"]!["action"]!.ToString()));
        Assert.Null(detail["decision"]!["cargoCheck"]);
        Assert.Contains($"Trần Thị Mai đã xem {trip.Robot.RobotCode}: chưa lấy hàng", Texts(detail));
        Assert.Contains("Trần Thị Mai chọn xử lý như robot hỏng (B1: hàng còn ở điểm lấy)", Texts(detail));
        Assert.Equal(["STOP"], await CommandsAsync(trip.Robot.RobotCode));
    }

    [Fact]
    public async Task What_a_lost_robot_already_delivered_is_not_delivered_again_by_hand()
    {
        var (trip, code) = await LostAsync(loaded: true);
        var (given, left) = (Of(trip, "F2-ICU"), Of(trip, "F2-WARD-A"));
        Assert.False((bool)(await DetailAsync(code))["decision"]!["cargoCheck"]!["canBeAtPickup"]!);
        (await ActAsync(code, new { action = "AS_FAULT", cargo = "PICKUP" })).IsProblem(400, "VALIDATION");

        var detail = (await ActAsync(code, new { action = "AS_FAULT", cargo = "ONBOARD", received = new[] { given.MissionCode } })).Body!["incident"]!;
        Assert.Equal(("B5 → B2", "HUMAN"), (detail["doc"]!["code"]!.ToString(), detail["decision"]!["proposal"]!["action"]!.ToString()));
        Assert.Contains($"Trần Thị Mai đã xem {trip.Robot.RobotCode}: khoa đã nhận {given.MissionCode}, còn trong robot {left.MissionCode}", Texts(detail));
        Assert.Equal([left.MissionCode], detail["remaining"]!.AsArray().Select(task => task!["id"]!.ToString()));
        Assert.Equal((MissionStatus.CompletedByHuman, MissionStatus.InProgress), ((await MissionAsync(given.Id)).Status, (await MissionAsync(left.Id)).Status));
        Assert.Equal($"{code}: Trần Thị Mai xác nhận khoa đã nhận hàng", await ReasonAsync(given.Id));

        var name = detail["decision"]!["operators"]![0]!["name"]!.ToString();
        Assert.Equal(200, (await ActAsync(code, new { action = "ACCEPT", assignee = name })).Status);
        var done = (await ActAsync(code, new { action = "HUMAN_DONE", after = "MAINTENANCE" })).Body!["incident"]!;
        Assert.StartsWith($"{name} đã giao tay 1 điểm (COMPLETED_BY_HUMAN)", done["resolution"]!["text"]!.ToString());
        Assert.Equal((MissionStatus.CompletedByHuman, $"{code}: {name} giao tay"), ((await MissionAsync(left.Id)).Status, await ReasonAsync(left.Id)));
        Assert.Equal(TripStatus.Aborted, await TripStatusAsync(trip.Id));
    }

    [Fact]
    public async Task Nobody_is_sent_when_every_department_has_its_cargo()
    {
        var (trip, code) = await LostAsync(loaded: true);
        var detail = (await ActAsync(code, new { action = "AS_FAULT", cargo = "ONBOARD", received = trip.Missions.Select(mission => mission.MissionCode) })).Body!["incident"]!;
        Assert.Equal("MAINTENANCE", detail["decision"]!["proposal"]!["action"]!.ToString());
        Assert.Empty(detail["remaining"]!.AsArray());
        Assert.Equal(200, (await ActAsync(code, new { action = "ACCEPT" })).Status);
        Assert.Equal((TripStatus.Completed, RobotState.Maintenance), (await TripStatusAsync(trip.Id), (await RobotAsync(trip.Robot.RobotCode)).State));
        Assert.All(trip.Missions, mission => Assert.Equal(MissionStatus.CompletedByHuman, MissionAsync(mission.Id).Result.Status));
        Assert.True(await api.DbAsync(db => db.TripStops.Where(stop => stop.TripId == trip.Id).AllAsync(stop => stop.Status == TripStopStatus.Done && stop.DepartedAt != null)));
    }

    [Fact]
    public async Task Cargo_loaded_while_the_robot_was_lost_is_taken_from_the_robot_not_from_the_store()
    {
        // A free robot of the same type is there: with the last message (cargo at the pickup) it would get the trip and fetch the cargo again.
        var (trip, code) = await LostAsync(loaded: false, spare: true);
        var detail = (await ActAsync(code, new { action = "AS_FAULT", cargo = "ONBOARD" })).Body!["incident"]!;
        Assert.Equal(("decide", "HUMAN", 2), (detail["phase"]!["key"]!.ToString(), detail["decision"]!["proposal"]!["action"]!.ToString(), detail["remaining"]!.AsArray().Count));
        Assert.Contains($"Trần Thị Mai đã xem {trip.Robot.RobotCode}: hàng đang trong robot", Texts(detail));
        Assert.Equal(1, await api.DbAsync(db => db.Trips.CountAsync()));
        Assert.All(await api.DbAsync(db => db.Missions.AsNoTracking().ToListAsync()), mission =>
            Assert.True(mission is { Status: MissionStatus.InProgress, OnboardSince: not null, PickedUpAt: not null }));
        Assert.Equal((TripStatus.InProgress, TripStopStatus.Done), (await TripStatusAsync(trip.Id),
            await api.DbAsync(db => db.TripStops.Where(stop => stop.TripId == trip.Id && stop.Action == TripStopAction.Pickup).Select(stop => stop.Status).SingleAsync())));
    }

    [Fact]
    public async Task An_open_incident_follows_what_the_robot_did_while_it_was_lost()
    {
        var (trip, code) = await LostAsync(loaded: false);
        Assert.Equal(200, (await ActAsync(code, new { action = "AS_FAULT", cargo = "PICKUP" })).Status);
        // It had loaded after all, and its STOP is too old to be repeated.
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await SentAsync("STOP", minutesAgo: 11);
        for (var i = 0; i < 2; i++) await BackAsync(trip); // noticed twice (event and monitor)

        var detail = await DetailAsync(code);
        Assert.Equal(("decide", "B5 → B2", "HUMAN"), (detail["phase"]!["key"]!.ToString(), detail["doc"]!["code"]!.ToString(), detail["decision"]!["proposal"]!["action"]!.ToString()));
        Assert.Single(Texts(detail), $"{trip.Robot.RobotCode} có mạng lại, vẫn xử lý như robot hỏng. Trong lúc mất mạng robot đã lấy hàng, hàng đang trong robot");
        Assert.Equal(["STOP", "STOP"], await CommandsAsync(trip.Robot.RobotCode));
    }

    [Fact]
    public async Task Cargo_of_a_failed_delivery_is_free_again_once_the_robot_is_given_up()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        var mission = trip.Missions.Single();
        await ApplyAsync(trip, TripExecutionEventType.DeliveryFailed, mission: mission.Id);
        (await oper.PostAsync($"/tasks/{mission.MissionCode}/redeliver")).IsProblem(409, "CARGO_ON_ROBOT");
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true });
        Assert.Equal("MAINTENANCE", (await DetailAsync(code))["decision"]!["proposal"]!["action"]!.ToString());
        Assert.Equal(200, (await ActAsync(code, new { action = "ACCEPT" })).Status);
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{mission.MissionCode}/redeliver")).Status);
    }

    /// <summary>One robot with cargo for ICU and WARD-A loses its connection, before or after the pickup. spare: another one is free.</summary>
    private async Task<(Trip Trip, string Code)> LostAsync(bool loaded, bool spare = false)
    {
        await ConnectAsync("MED-02", false);
        var codes = new List<string>();
        foreach (var department in new[] { "F2-ICU", "F2-WARD-A" })
            codes.Add((await oper.PostAsync("/requests", new { department, itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" })).Body!["tasks"]![0]!["id"]!.ToString());
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        // Without the AI every trip gets one mission: both are put on the robot by hand.
        foreach (var mission in codes) await oper.PatchAsync($"/plans/current/tasks/{mission}", new { robotId = "MED-01" });
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        var trip = await api.DbAsync(db => db.Trips.Include(value => value.Robot).Include(value => value.Missions).ThenInclude(mission => mission.ToLocation).SingleAsync());
        Assert.Equal(("MED-01", 2), (trip.Robot.RobotCode, trip.Missions.Count));
        if (loaded)
        {
            await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
            await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        }
        await ConnectAsync("MED-01", false);
        if (spare) await ConnectAsync("MED-02", true);
        return (trip, await RaiseAsync(new RaiseIncidentRequest { Type = "DISCONNECTED", RobotId = trip.RobotId }));
    }

    private Task<int> ConnectAsync(string robot, bool connected) => api.DbAsync(db => db.Robots.Where(value => value.RobotCode == robot)
        .ExecuteUpdateAsync(set => set.SetProperty(value => value.IsConnected, connected)));
    private Task<int> SentAsync(string command, int minutesAgo) => api.DbAsync(db => db.RobotCommandOutbox.Where(row => row.CommandType == command)
        .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RobotCommandOutboxStatus.Sent).SetProperty(row => row.SentAt, DateTime.UtcNow.AddMinutes(-minutesAgo))));
    private Task<bool> BackAsync(Trip trip) => api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.RobotReconnectedAsync(trip.RobotId); return true; });
    private Task<TripStatus> TripStatusAsync(Guid id) => api.DbAsync(db => db.Trips.Where(trip => trip.Id == id).Select(trip => trip.Status).SingleAsync());
    private Task<string?> ReasonAsync(Guid mission) => api.DbAsync(db => db.MissionStatusHistories.Where(line => line.MissionId == mission).OrderByDescending(line => line.ChangedAt)
        .Select(line => line.Reason).FirstAsync());
    private static Mission Of(Trip trip, string department) => trip.Missions.Single(mission => mission.ToLocation!.Code == department);

    [Fact]
    public async Task A1_go_on_fails_the_compartment_and_lets_the_robot_go()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        var mission = trip.Missions.Single();
        var code = await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "NOT_RECEIVED", RobotId = trip.RobotId, Alert = true, Cargo = IncidentCargoState.Onboard, MissionIds = [mission.Id], StopLocationCode = "F2-ICU",
            Proposal = IncidentAction.GoOn, Why = "Hồi sức tích cực chưa lấy hàng sau 3:00, cảm biến ngăn 1 vẫn còn hàng"
        });
        var detail = await DetailAsync(code);
        Assert.Equal(("A1", "MISSION", "Nhiệm vụ"), (detail["doc"]!["code"]!.ToString(), detail["category"]!.ToString(), detail["categoryName"]!.ToString()));
        Assert.Equal(["Phát hiện: Khoa chưa lấy hàng (người nhận vắng) · Hồi sức tích cực chưa lấy hàng sau 3:00, cảm biến ngăn 1 vẫn còn hàng", "Đề xuất: Cho robot đi tiếp (ghi giao không thành công)"], Texts(detail));
        Assert.Equal(["WAIT_MORE"], detail["decision"]!["options"]!.AsArray().Select(option => option!["action"]!.ToString()).ToList());
        Assert.Equal("Chờ thêm 2 phút (robot đứng chờ tiếp)", detail["decision"]!["options"]![0]!["label"]!.ToString());
        Assert.Equal($"{trip.Robot.RobotCode} đang đứng ở Hồi sức tích cực", detail["cargoNote"]![0]!["text"]!.ToString());

        Assert.Equal(200, (await ActAsync(code, new { action = "GO_ON" })).Status);
        var failed = await MissionAsync(mission.Id);
        Assert.Equal((MissionStatus.DeliveryFailed, MissionFailReason.NoRecipient), (failed.Status, failed.FailReason));
        Assert.Equal(["CONFIRM"], await CommandsAsync(trip.Robot.RobotCode));
        Assert.Equal("Trần Thị Mai cho robot đi tiếp; ngăn còn hàng ghi DELIVERY_FAILED (người nhận vắng)", (await AlertAsync(code)).ResolutionNote);
    }

    [Fact]
    public async Task A1_wait_more_extends_the_wait_of_the_robot()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        var code = await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "NOT_RECEIVED", RobotId = trip.RobotId, Alert = true, Cargo = IncidentCargoState.Onboard, MissionIds = [trip.Missions.Single().Id], StopLocationCode = "F2-ICU", Proposal = IncidentAction.GoOn
        });
        Assert.Equal(200, (await ActAsync(code, new { action = "WAIT_MORE" })).Status);
        Assert.Equal(MissionStatus.InProgress, (await MissionAsync(trip.Missions.Single().Id)).Status);
        var extend = await api.DbAsync(db => db.RobotCommandOutbox.SingleAsync(command => command.RobotId == trip.RobotId && command.CommandType != "DISPATCH_TRIP"));
        Assert.Equal("EXTEND", extend.CommandType);
        Assert.Equal(120, (int)JsonNode.Parse(extend.PayloadJson)!["seconds"]!);
        Assert.Equal("Trần Thị Mai chọn chờ thêm 2 phút, robot đứng chờ tiếp", (await AlertAsync(code)).ResolutionNote);
    }

    [Fact]
    public async Task A5_go_partial_sends_the_missing_mission_back_to_the_queue()
    {
        var trip = await DispatchAsync();
        var mission = trip.Missions.Single();
        var code = await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "PICKUP_SHORT", RobotId = trip.RobotId, Alert = true, Cargo = IncidentCargoState.Pickup, MissionIds = [mission.Id], Proposal = IncidentAction.WaitMore,
            Why = "hết thời gian xếp hàng mà ngăn 1 chưa có hàng"
        });
        Assert.Equal("Chờ thêm (kho xếp nốt hàng)", (await DetailAsync(code))["decision"]!["proposal"]!["label"]!.ToString());
        (await ActAsync(code, new { action = "HUMAN", assignee = "Trần Thị Mai" })).IsProblem(409, "ACTION_NOT_ALLOWED");
        Assert.Equal(200, (await ActAsync(code, new { action = "GO_PARTIAL" })).Status);
        Assert.Equal((MissionStatus.Rescheduled, MissionPriority.Normal), ((await MissionAsync(mission.Id)).Status, (await MissionAsync(mission.Id)).Priority));
        Assert.Equal(TripStopStatus.Skipped, await api.DbAsync(db => db.TripStops.Where(stop => stop.TripId == trip.Id && stop.Seq == 2).Select(stop => stop.Status).SingleAsync()));
        Assert.Equal(["SKIP", "CONFIRM"], await CommandsAsync(trip.Robot.RobotCode));
        var skip = JsonNode.Parse(await api.DbAsync(db => db.RobotCommandOutbox.Where(command => command.CommandType == "SKIP").Select(command => command.PayloadJson).SingleAsync()))!;
        Assert.Equal((trip.TripCode, 2), (skip["orderId"]!.ToString(), (int)skip["stopSeqs"]![0]!));
    }

    [Fact]
    public async Task B3_the_robot_clears_the_way_itself_or_gives_up_after_three_tries()
    {
        var trip = await DispatchAsync();
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "OBSTACLE", RobotId = trip.RobotId, SelfFixSucceeds = true });
        var detail = await DetailAsync(code);
        Assert.Equal(("self", "B3", 0, 3), (detail["phase"]!["key"]!.ToString(), detail["doc"]!["code"]!.ToString(), (int)detail["self"]!["tries"]!, (int)detail["self"]!["max"]!));
        (await ActAsync(code, new { action = "NOTIFY" })).IsProblem(409, "ACTION_NOT_ALLOWED", "Sự cố này không chờ Operator quyết định");

        async Task AdvanceAsync(int seconds)
        {
            api.Clock.Offset += TimeSpan.FromSeconds(seconds);
            await api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.AdvanceSelfFixAsync(); return true; });
        }
        await AdvanceAsync(9);
        Assert.Equal(("self", 1), ((await DetailAsync(code))["phase"]!["key"]!.ToString(), (int)(await DetailAsync(code))["self"]!["tries"]!));
        await AdvanceAsync(8);
        detail = await DetailAsync(code);
        Assert.Equal(("done", $"{trip.Robot.RobotCode} tự xử lý thành công sau 2 lần (thử lại), tiếp tục chuyến"), (detail["phase"]!["key"]!.ToString(), detail["resolution"]!["text"]!.ToString()));
        Assert.Equal(["STOP", "RESUME"], await CommandsAsync(trip.Robot.RobotCode));

        // Without a free robot of the same type the Operator decides (with one, B1 hands the trip over).
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode != trip.Robot.RobotCode).ExecuteUpdateAsync(set => set.SetProperty(robot => robot.IsConnected, false)));
        var failing = await RaiseAsync(new RaiseIncidentRequest { Type = "OBSTACLE", RobotId = trip.RobotId, SelfFixSucceeds = false });
        for (var i = 0; i < 3; i++) await AdvanceAsync(9);
        detail = await DetailAsync(failing);
        Assert.Equal(("decide", "B3 → B1", true, "crit"), (detail["phase"]!["key"]!.ToString(), detail["doc"]!["code"]!.ToString(), (bool)detail["selfFailed"]!, detail["severity"]!["key"]!.ToString()));
        Assert.Contains("Robot không tự xử lý được: dừng nhiệm vụ, robot ở trạng thái ERROR, đứng yên tại chỗ, chờ Operator", Texts(detail));
        Assert.Equal(RobotState.Error, (await RobotAsync(trip.Robot.RobotCode)).State);
    }

    [Fact]
    public async Task Resume_after_no_route_lets_the_robot_go_on()
    {
        var trip = await DispatchAsync();
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "NO_ROUTE", RobotId = trip.RobotId, StopRobot = true });
        Assert.Equal(("RESUME", "B4"), ((await DetailAsync(code))["decision"]!["proposal"]!["action"]!.ToString(), (await DetailAsync(code))["doc"]!["code"]!.ToString()));
        Assert.Equal(200, (await ActAsync(code, new { action = "ACCEPT" })).Status);
        Assert.Equal(RobotState.OnTrip, (await RobotAsync(trip.Robot.RobotCode)).State);
        Assert.Equal(["STOP", "RESUME"], await CommandsAsync(trip.Robot.RobotCode));
        Assert.Equal($"Operator xác nhận đã gỡ không còn đường đi, {trip.Robot.RobotCode} tiếp tục chuyến", (await AlertAsync(code)).ResolutionNote);
    }

    [Fact]
    public async Task An_idle_robot_with_a_fault_goes_to_maintenance_or_charging()
    {
        var robot = await RobotIdAsync("MED-01");
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = robot, StopRobot = true });
        var detail = await DetailAsync(code);
        Assert.Equal(("MAINTENANCE", "B1", "Robot không chở hàng"), (detail["decision"]!["proposal"]!["action"]!.ToString(), detail["doc"]!["code"]!.ToString(), detail["cargoNote"]![0]!["text"]!.ToString()));
        Assert.Equal(["CHARGE"], detail["decision"]!["options"]!.AsArray().Select(option => option!["action"]!.ToString()).ToList());
        Assert.Equal(200, (await ActAsync(code, new { action = "CHARGE" })).Status);
        Assert.Equal(RobotState.Charging, (await RobotAsync("MED-01")).State);
        Assert.Equal("Gửi robot về trạm sạc", (await AlertAsync(code)).ResolutionNote);
        Assert.Equal(["STOP", "CANCEL", "CHARGE"], await CommandsAsync("MED-01"));
    }

    [Theory]
    [InlineData("BROKER_DOWN", "robot tự nối lại")]
    [InlineData("AI_DOWN", "thuật toán dự phòng")]
    [InlineData("SCHEDULE_LATE", "robot rảnh đầu tiên")]
    public async Task An_incident_of_the_system_does_not_send_a_robot_to_maintenance(string type, string expected)
    {
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = type });
        var why = (await oper.GetAsync($"/incidents/{code}")).Body!["decision"]!["why"]!.ToString();
        Assert.Contains(expected, why);
        Assert.DoesNotContain("bảo trì", why);
    }

    [Fact]
    public async Task The_numbers_of_today_leave_out_the_incidents_of_earlier_days()
    {
        var earlier = await RaiseAsync(new RaiseIncidentRequest { Type = "AI_DOWN" });
        Assert.Equal(200, (await ActAsync(earlier, new { action = "NOTIFY" })).Status);
        await api.DbAsync(db => db.Alerts.Where(alert => alert.AlertCode == earlier).ExecuteUpdateAsync(set => set
            .SetProperty(alert => alert.CreatedAt, alert => alert.CreatedAt.AddDays(-2)).SetProperty(alert => alert.ResolvedAt, alert => alert.ResolvedAt!.Value.AddDays(-2))));
        var today = await RaiseAsync(new RaiseIncidentRequest { Type = "SCHEDULE_LATE" });
        Assert.Equal(200, (await ActAsync(today, new { action = "NOTIFY" })).Status);

        var list = (await oper.GetAsync("/incidents?filter=all")).Body!;
        Assert.Equal([today, earlier], list["items"]!.AsArray().Select(value => value!["id"]!.ToString()).ToList());
        Assert.Equal((0, 1, 1, 1), ((int)list["stats"]!["open"]!, (int)list["stats"]!["resolved"]!, (int)list["stats"]!["byOperator"]!, (int)list["stats"]!["total"]!));
    }

    [Fact]
    public async Task The_list_counts_every_tab_and_a_floor_sees_its_own_incidents_and_the_system()
    {
        var trip = await DispatchAsync();
        var robot = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true, IgnoreSpare = true });
        var system = await RaiseAsync(new RaiseIncidentRequest { Type = "AI_DOWN" });
        Assert.Equal(system, await RaiseAsync(new RaiseIncidentRequest { Type = "AI_DOWN" }));
        Assert.Equal(200, (await ActAsync(system, new { action = "NOTIFY" })).Status);

        var list = (await oper.GetAsync("/incidents")).Body!;
        Assert.Equal("open", list["filter"]!.ToString());
        Assert.Equal(["open:1", "ROBOT:1", "MISSION:0", "SYSTEM:1", "all:2"], list["filters"]!.AsArray().Select(tab => $"{tab!["key"]}:{tab["count"]}").ToList());
        Assert.Equal("Đang mở", list["filters"]![0]!["label"]!.ToString());
        var item = Assert.Single(list["items"]!.AsArray())!;
        Assert.Equal((robot, trip.Robot.RobotCode, "OPEN", "Robot báo lỗi", "B1"), (item["id"]!.ToString(), item["robotId"]!.ToString(), item["status"]!.ToString(), item["typeName"]!.ToString(), item["doc"]!["code"]!.ToString()));
        Assert.Equal(robot, list["defaultId"]!.ToString());
        Assert.Equal((1, 1, 1, 0, 2), ((int)list["stats"]!["open"]!, (int)list["stats"]!["resolved"]!, (int)list["stats"]!["byOperator"]!, (int)list["stats"]!["auto"]!, (int)list["stats"]!["total"]!));
        var all = (await oper.GetAsync("/incidents?filter=all")).Body!;
        Assert.Equal([robot, system], all["items"]!.AsArray().Select(value => value!["id"]!.ToString()).ToList());
        Assert.Equal(("—", "E3", "Đã xử lý"), (all["items"]![1]!["robotId"]!.ToString(), all["items"]![1]!["doc"]!["code"]!.ToString(), all["items"]![1]!["phase"]!["label"]!.ToString()));

        var other = await api.LoginAsync("Operator2");
        Assert.Equal([system], (await other.GetAsync("/incidents?filter=all")).Body!["items"]!.AsArray().Select(value => value!["id"]!.ToString()).ToList());
        (await other.GetAsync($"/incidents/{robot}")).IsProblem(404, "NOT_FOUND", "Không có sự cố này");
        (await other.PostAsync($"/incidents/{robot}/actions", new { action = "ACCEPT" })).IsProblem(403, "FLOOR_FORBIDDEN");
        var supervisor = await api.LoginAsync("Supervisor1");
        Assert.Equal(200, (await supervisor.GetAsync($"/incidents/{robot}")).Status);
        Assert.Equal(403, (await supervisor.PostAsync($"/incidents/{robot}/actions", new { action = "ACCEPT" })).Status);
        (await oper.GetAsync("/incidents/SC-99999")).IsProblem(404, "NOT_FOUND", "Không có sự cố này");

        var robots = (await oper.GetAsync("/robots")).Body!["robots"]!.AsArray();
        var marker = robots.Single(value => value!["id"]!.ToString() == trip.Robot.RobotCode)!;
        Assert.Equal((robot, "decide", "Robot báo lỗi"), (marker["incident"]!["id"]!.ToString(), marker["incident"]!["phase"]!.ToString(), marker["incident"]!["typeName"]!.ToString()));
        Assert.Equal($"{robot} · Robot báo lỗi", marker["activity"]!.ToString());
    }

    [Fact]
    public async Task A_person_sent_is_drawn_next_to_the_robot()
    {
        var trip = await DispatchAsync();
        await AtDepartmentAsync(trip);
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "FAULT", RobotId = trip.RobotId, StopRobot = true });
        Assert.Equal(200, (await ActAsync(code, new { action = "HUMAN", assignee = "Trần Thị Mai" })).Status);
        var human = Assert.Single((await oper.GetAsync("/robots")).Body!["humans"]!.AsArray())!;
        Assert.Equal((code, "F2", "Mai"), (human["incidentId"]!.ToString(), human["floor"]!.ToString(), human["name"]!.ToString()));
        Assert.InRange((int)(await DetailAsync(code))["human"]!["elapsedSeconds"]!, 0, 5);
    }

    [Fact]
    public async Task Development_scenarios_are_not_served_outside_development()
    {
        (await oper.GetAsync("/dev/scenarios?code=B2")).IsProblem(404, "NOT_FOUND");
        (await oper.PostAsync("/dev/scenarios", new { code = "B2" })).IsProblem(404, "NOT_FOUND");
    }

    [Fact]
    public void The_live_store_reports_a_robot_that_comes_back()
    {
        var clock = new TestClock();
        var store = new RobotLiveStore(clock);
        store.SetRobots([new RobotListItemResponse { Id = Guid.NewGuid(), RobotCode = "MED-01", Type = "MED_CART", TypeName = "Xe thuốc", Floor = "F2", FloorName = "F2", State = "AVAILABLE", IsConnected = true, Battery = 90 }]);
        RobotStateMessage State() => new("MED-01", clock.GetUtcNow(), 1, 1, 0, 90, 0, "IDLE");
        store.Accept(State(), out _, out var first);
        Assert.DoesNotContain(first, item => item.Type == "RECONNECTED");
        clock.Offset += TimeSpan.FromSeconds(10);
        Assert.Single(store.MarkStaleOffline(TimeSpan.FromSeconds(5)));
        store.Accept(State(), out _, out var back);
        Assert.Contains(back, item => item.Type == "RECONNECTED");
    }
}
