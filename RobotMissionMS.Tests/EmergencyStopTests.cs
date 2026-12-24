using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>BR-54, emergency stop of SC-13 and SC-14: POST /robots/{id}/commands. A stop pressed by a person is only ended by a person.</summary>
[Collection("api")]
public sealed class EmergencyStopTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<ApiReply> SendAsync(string robot, string command) => oper.PostAsync($"/robots/{robot}/commands", new { command });

    private Task<List<RobotCommandOutbox>> SentAsync(string robot) => api.DbAsync(db => db.RobotCommandOutbox.AsNoTracking().Where(row => row.Robot.RobotCode == robot)
        .OrderBy(row => row.NextAttemptAt).ToListAsync());

    private static string? By(RobotCommandOutbox row) => JsonNode.Parse(row.PayloadJson)!["by"]?.ToString();

    private async Task<string> RaiseAsync(RaiseIncidentRequest request)
    {
        var result = await api.ServiceAsync<IIncidentCommandService, IncidentCommandResult>(service => service.RaiseAsync(request));
        Assert.True(result.IsSuccess, result.Error.ToString());
        return result.Code!;
    }

    private Task<Guid> RobotIdAsync(string code) => api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == code).Select(robot => robot.Id).SingleAsync());

    [Fact]
    public async Task Stop_and_resume_go_to_the_robot_as_decisions_of_a_person_and_show_in_the_feed()
    {
        var stop = await SendAsync("MED-01", "STOP");
        Assert.Equal((202, "STOP", "PENDING"), (stop.Status, stop.Text("command"), stop.Text("status")));
        Assert.Equal(202, (await SendAsync("MED-01", "RESUME")).Status);

        var rows = await SentAsync("MED-01");
        Assert.Equal([("STOP", "OPERATOR"), ("RESUME", "OPERATOR")], rows.Select(row => (row.CommandType, By(row)!)).ToList());
        Assert.All(rows, row => Assert.Equal("rmms/v1/MED-01/command", row.Topic));

        var feed = (await oper.GetAsync("/events")).Body!["items"]!.AsArray().Select(item => $"{item!["kind"]}:{item["text"]}").ToList();
        Assert.Contains("warn:Đã gửi lệnh dừng khẩn tới MED-01", feed);
        Assert.Contains("info:Đã cho MED-01 chạy tiếp sau dừng khẩn", feed);
        var logs = (await (await api.AdminAsync()).GetAsync("/logs")).Body!["items"]!.AsArray();
        Assert.Contains(logs, item => item!["act"]!.ToString() == "Dừng khẩn robot" && item["obj"]!.ToString() == "Đã gửi lệnh dừng khẩn tới MED-01");
    }

    [Fact]
    public async Task Only_the_floor_of_the_operator_a_known_command_and_a_connected_robot_are_accepted()
    {
        (await SendAsync("MED-01", "MOVE")).IsProblem(400, "VALIDATION");
        (await SendAsync("MED-03", "STOP")).IsProblem(403, "FLOOR_FORBIDDEN");
        (await SendAsync("MED-99", "STOP")).IsProblem(404, "ROBOTS_NOT_FOUND");
        Assert.Equal(403, (await (await api.LoginAsync("Supervisor1")).PostAsync("/robots/MED-01/commands", new { command = "STOP" })).Status);
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-01").ExecuteUpdateAsync(set => set.SetProperty(robot => robot.IsConnected, false)));
        (await SendAsync("MED-01", "STOP")).IsProblem(409, "ROBOTS_OFFLINE", "MED-01 đang mất kết nối");
        Assert.Empty(await SentAsync("MED-01"));
    }

    [Fact]
    public async Task A_robot_stopped_by_an_incident_goes_on_from_the_incident_but_can_always_be_stopped()
    {
        var code = await RaiseAsync(new RaiseIncidentRequest { Type = "NO_ROUTE", RobotId = await RobotIdAsync("MED-01"), StopRobot = true });
        (await SendAsync("MED-01", "RESUME")).IsProblem(409, "ROBOTS_OPEN_INCIDENT", "MED-01 đang có sự cố chưa xử lý. Cho chạy tiếp ở màn Sự cố.");
        Assert.Equal(202, (await SendAsync("MED-01", "STOP")).Status);

        // The decision on the incident is one of a person too, so it ends the stop.
        Assert.Equal(200, (await oper.PostAsync($"/incidents/{code}/actions", new { action = "RESUME" })).Status);
        Assert.Equal([("STOP", null), ("STOP", "OPERATOR"), ("RESUME", "OPERATOR")], (await SentAsync("MED-01")).Select(row => (row.CommandType, By(row))).ToList());
    }

    [Fact]
    public async Task The_resume_after_an_obstacle_is_automatic_and_says_so()
    {
        await RaiseAsync(new RaiseIncidentRequest { Type = "OBSTACLE", RobotId = await RobotIdAsync("MED-01"), SelfFixSucceeds = true });
        Assert.Equal(202, (await SendAsync("MED-01", "STOP")).Status);
        foreach (var seconds in new[] { 9, 8 })
        {
            api.Clock.Offset += TimeSpan.FromSeconds(seconds);
            await api.ServiceAsync<IIncidentCommandService, bool>(async service => { await service.AdvanceSelfFixAsync(); return true; });
        }
        var rows = await SentAsync("MED-01");
        Assert.Equal(["STOP", "STOP", "RESUME"], rows.Select(row => row.CommandType).Order().Reverse().ToList());
        Assert.Null(By(rows.Single(row => row.CommandType == "RESUME")));
        Assert.Equal(1, rows.Count(row => By(row) == "OPERATOR"));
    }

    [Theory]
    [InlineData("ON_TRIP", null, true, "Dừng khẩn")]
    [InlineData("AVAILABLE", null, true, "Dừng khẩn")]
    [InlineData("ON_TRIP", "DECIDE", true, "Dừng khẩn")]
    [InlineData("ON_TRIP", "SELF", false, "Báo lỗi")]
    [InlineData("ERROR", "DECIDE", false, "Báo lỗi")]
    public void The_web_offers_resume_only_for_a_stop_of_a_person(string state, string? phase, bool stopped, string label)
    {
        var row = new RobotListItemResponse
        {
            Id = Guid.NewGuid(), RobotCode = "MED-01", Type = "MED_CART", TypeName = "Xe thuốc", Floor = "F2", FloorName = "Tầng 2", State = state, IsConnected = true, Battery = 90,
            ActiveTripCode = "L-101", IncidentCode = phase is null ? null : "SC-001", IncidentType = phase is null ? null : "OBSTACLE", IncidentPhase = phase
        };
        RobotStateMessage Reports(string? error, string? by = null) =>
            new("MED-01", DateTimeOffset.UtcNow, 1, 1, 0, 90, 0, error is null ? "MOVING" : "ERROR", "L-101", Error: error, StoppedBy: by);
        FrontendRobot Shown(RobotStateMessage message, bool connected = true) =>
            row.ToFrontendRobot(new RobotLiveView(row, message, connected, DateTime.UtcNow), new RobotLiveCatalog());

        var robot = Shown(Reports("OPERATOR_STOP"));
        Assert.Equal(("fault", "ERROR", "crit", stopped, label), (robot.DisplayState, robot.Status, robot.StateTone, robot.OperatorStopped, robot.StateLabel));
        Assert.Equal("L-101", robot.TripId);
        // A person pressed it while the robot was clearing the way itself (SELF): the robot says so. Only an incident that broke the robot is stronger.
        Assert.Equal(state != "ERROR", Shown(Reports("OPERATOR_STOP", "OPERATOR")).OperatorStopped);
        Assert.False(Shown(Reports("MOTOR")).OperatorStopped);
        Assert.False(Shown(Reports(null)).OperatorStopped);
        Assert.False(Shown(Reports("OPERATOR_STOP"), connected: false).OperatorStopped);
    }

    [Fact]
    public async Task A_stop_wakes_the_outbox_at_once()
    {
        var signal = new RobotCommandOutboxSignal();
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
        signal.Wake();
        signal.Wake();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
    }
}
