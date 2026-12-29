using System.Text;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>SC-07 Nhật ký (pgLogs of engine.js) and the MQTT screen of the Administrator (pgMqtt).</summary>
[Collection("api")]
public sealed class LogsTests(ApiFixture api) : IAsyncLifetime
{
    public Task InitializeAsync() => api.ClearOperationsAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private Task SeedAsync() => api.DbAsync(async db =>
    {
        var admin = await db.Users.SingleAsync(user => user.Username == "Admin12345");
        var robot = await db.Robots.SingleAsync(value => value.RobotCode == "MED-01");
        var at = DateTime.UtcNow.AddMinutes(-10);
        db.ActivityLogs.AddRange(
            new ActivityLog { UserId = admin.Id, Timestamp = at, Action = "SYSTEM_CONFIGURATION_UPDATED", TargetObject = "SystemSettings", DisplayText = "pin thấp 25 → 20" },
            new ActivityLog { UserId = admin.Id, Timestamp = at.AddMinutes(1), Action = "ROBOT_SUSPENDED", TargetObject = $"Robot:{robot.Id:D}" },
            new ActivityLog { Timestamp = at.AddMinutes(2), Action = "SCHEDULE_RUN_LATE", TargetObject = $"ScheduleRun:{Guid.NewGuid():D}" },
            new ActivityLog { UserId = admin.Id, Timestamp = at.AddMinutes(3), Action = "AUTH_REFRESH", TargetObject = "AuthSession:x" },
            new ActivityLog { UserId = admin.Id, Timestamp = at.AddMinutes(4), Action = "ITEM_UPDATED", TargetObject = "Item:TH-NACL", DisplayText = "=SUM(1) \"x\", y" });
        await db.SaveChangesAsync();
    });

    [Fact]
    public async Task The_log_is_for_the_supervisor_and_the_administrator()
    {
        Assert.Equal(403, (await (await api.LoginAsync("Operator1")).GetAsync("/logs")).Status);
        Assert.Equal(403, (await (await api.LoginAsync("Operator1")).GetAsync("/logs/export")).Status);
        Assert.Equal(200, (await (await api.LoginAsync("Supervisor1")).GetAsync("/logs")).Status);
        (await api.Client().GetAsync("/logs")).IsProblem(401, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Lines_have_labels_names_and_codes_instead_of_guids()
    {
        await SeedAsync();
        var sup = await api.LoginAsync("Supervisor1");
        var all = (await sup.GetAsync("/logs")).Body!;
        var items = all["items"]!.AsArray();
        Assert.DoesNotContain("AUTH_REFRESH", items.Select(item => item!["act"]!.ToString()));
        var suspended = items.Single(item => item!["act"]!.ToString() == "Tạm ngưng robot")!;
        Assert.Equal(("MED-01", "Administrator"), (suspended["obj"]!.ToString(), suspended["role"]!.ToString()));
        Assert.Matches("^[0-2][0-9]:[0-5][0-9]$", suspended["t"]!.ToString());
        var late = items.Single(item => item!["act"]!.ToString() == "Lịch chờ robot quá lâu")!;
        Assert.Equal(("Hệ thống", "Hệ thống", "ScheduleRun"), (late["who"]!.ToString(), late["role"]!.ToString(), late["obj"]!.ToString()));
        Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}", items.ToJsonString());
        Assert.Contains("Hệ thống", all["actors"]!.AsArray().Select(name => name!.ToString()));
        Assert.Contains("Sửa cấu hình", all["actions"]!.AsArray().Select(name => name!.ToString()));
        Assert.Equal(300, (int)all["pageSize"]!);

        Assert.Equal(["Tạm ngưng robot"], (await sup.GetAsync("/logs?act=Tạm ngưng robot")).Body!["items"]!.AsArray().Select(item => item!["act"]!.ToString()));
        Assert.Equal(["Lịch chờ robot quá lâu"], (await sup.GetAsync("/logs?who=Hệ thống")).Body!["items"]!.AsArray().Select(item => item!["act"]!.ToString()));
        Assert.Equal(["Sửa cấu hình"], (await sup.GetAsync("/logs?q=PIN THẤP")).Body!["items"]!.AsArray().Select(item => item!["act"]!.ToString()));
        Assert.Equal(["Tạm ngưng robot"], (await sup.GetAsync("/logs?q=tạm ngưng")).Body!["items"]!.AsArray().Select(item => item!["act"]!.ToString()));
    }

    /// <summary>A line holds the ID of what it is about and the screen shows its code: whatever is shown has to be found.</summary>
    [Fact]
    public async Task A_line_is_found_by_the_code_the_screen_shows()
    {
        var oper = await api.LoginAsync("Operator1");
        Assert.Equal(201, (await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" })).Status);
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        Assert.Equal(200, (await oper.PostAsync("/robots/MED-02/charge")).Status);
        var kinds = await api.DbAsync(async db =>
        {
            var floor = await db.Zones.SingleAsync(zone => zone.Code == "F2");
            var waste = await db.MissionTypes.SingleAsync(type => type.Code == "WASTE_COLLECTION");
            var schedule = new MissionSchedule { Id = Guid.NewGuid(), Name = "Gom rác thử", MissionTypeId = waste.Id, ZoneId = floor.Id, DaysOfWeek = [1], RunTime = new TimeOnly(7, 0), CreatedAt = DateTime.UtcNow };
            var run = new MissionScheduleRun { Id = Guid.NewGuid(), ScheduleId = schedule.Id, ScheduledFor = DateTime.UtcNow, Status = ScheduleRunStatus.WaitingForRobot, CreatedAt = DateTime.UtcNow };
            var batch = new Batch { Id = Guid.NewGuid(), BatchCode = "LO-9001", ZoneId = floor.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.AddRange(schedule, run, batch);
            var about = new Dictionary<string, Guid>
            {
                ["User"] = (await db.Users.SingleAsync(user => user.Username == "Operator2")).Id, ["Robot"] = (await db.Robots.SingleAsync(robot => robot.RobotCode == "SUP-01")).Id,
                ["RobotType"] = (await db.RobotTypes.SingleAsync(type => type.TypeCode == "CLEAN_BOT")).Id, ["Trip"] = (await db.Trips.SingleAsync()).Id,
                ["Mission"] = (await db.Missions.SingleAsync()).Id, ["DispatchPlan"] = (await db.DispatchPlans.SingleAsync()).Id, ["Zone"] = floor.Id,
                ["Schedule"] = schedule.Id, ["ScheduleRun"] = run.Id, ["ChargingSession"] = (await db.ChargingSessions.SingleAsync()).Id,
                ["ChargingStation"] = (await db.ChargingStations.OrderBy(station => station.Location.Code).FirstAsync()).Id, ["Batch"] = batch.Id,
                ["Request"] = (await db.Requests.SingleAsync()).Id, ["RobotCommandOutbox"] = (await db.RobotCommandOutbox.FirstAsync(row => row.CommandType == "DISPATCH_TRIP")).Id
            };
            db.ActivityLogs.AddRange(about.Select(pair => new ActivityLog { Timestamp = DateTime.UtcNow, Action = "TEST_LINE", TargetObject = $"{pair.Key}:{pair.Value:D}" }));
            await db.SaveChangesAsync();
            return about.Keys.ToList();
        });

        var sup = await api.LoginAsync("Supervisor1");
        async Task<List<string>> ShownAsync(string q = "") => (await sup.GetAsync($"/logs?act=TEST_LINE&q={Uri.EscapeDataString(q)}")).Body!["items"]!.AsArray()
            .Select(item => item!["obj"]!.ToString()).ToList();
        var lines = await ShownAsync();
        Assert.Equal(kinds.Count, lines.Count);
        Assert.Empty(lines.Intersect(kinds)); // every line shows a code, not the name of its kind
        foreach (var line in lines) Assert.Contains(line, await ShownAsync(line.ToLowerInvariant()));
        var mission = lines.Single(line => line.StartsWith("NV-"));
        Assert.Equal([mission], await ShownAsync(mission));
        Assert.Equal([lines.Single(line => line.StartsWith("CH-"))], await ShownAsync("ch-"));
        Assert.Contains($"\"TEST_LINE\",\"{mission}\"", Encoding.UTF8.GetString(await sup.DownloadAsync("/logs/export?q=" + mission)));
    }

    [Fact]
    public async Task The_search_does_not_look_in_the_id_that_the_screen_hides()
    {
        await api.DbAsync(async db =>
        {
            var oper = await db.Users.SingleAsync(user => user.Username == "Operator2");
            db.ActivityLogs.AddRange(
                new ActivityLog { Timestamp = DateTime.UtcNow, Action = "TEST_LINE", TargetObject = "PasswordResetRequest:c0de1234-0000-4000-8000-000000000000" },
                new ActivityLog { Timestamp = DateTime.UtcNow, Action = "TEST_LINE", TargetObject = $"User:{oper.Id:D};Active:False" });
            await db.SaveChangesAsync();
        });
        var sup = await api.LoginAsync("Supervisor1");
        async Task<List<string>> ShownAsync(string q) => (await sup.GetAsync($"/logs?act=TEST_LINE&q={q}")).Body!["items"]!.AsArray().Select(item => item!["obj"]!.ToString()).ToList();
        Assert.Empty(await ShownAsync("c0de"));
        Assert.Empty(await ShownAsync("1234-00"));
        Assert.Equal(["PasswordResetRequest"], await ShownAsync("passwordreset"));
        Assert.Equal(["Operator2 · tắt"], await ShownAsync("operator2")); // the code is found when more text follows the ID
    }

    [Fact]
    public async Task The_export_is_a_csv_that_excel_opens()
    {
        await SeedAsync();
        var bytes = await (await api.AdminAsync()).DownloadAsync("/logs/export?act=" + Uri.EscapeDataString("Sửa mặt hàng"));
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes.Take(3));
        var lines = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Thời điểm,Người / hệ thống,Vai trò,Hành động,Đối tượng", lines[0]);
        Assert.Matches("""^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2},"[^"]+","Administrator","Sửa mặt hàng","'=SUM\(1\) ""x"", y"$""", lines[1]);
        Assert.Equal(2, lines.Length);
    }

    [Fact]
    public void The_mqtt_screen_keeps_the_last_messages_and_hides_the_periodic_state()
    {
        var log = new MqttMessageLog();
        var at = new DateTime(2026, 12, 6, 2, 0, 0, DateTimeKind.Utc);
        for (var index = 0; index < MqttMessageLog.Capacity + 20; index++)
            log.Add(new MqttMessageEntry(at.AddSeconds(index), index % 2 == 0 ? "rmms/v1/MED-01/state" : "rmms/v1/MED-01/order", $"{{\"n\":{index}}}"));
        log.Add(new MqttMessageEntry(at, "rmms/v1/MED-01/event", "not json"));

        var shown = log.Recent(FrontendMqttMessagesResponse.Limit, includeState: false).Select(entry => entry.ToFrontend()).ToList();
        Assert.Equal(80, shown.Count);
        Assert.Equal(("← robot", "rmms/v1/MED-01/event", "not json", "09:00:00"), (shown[0].Dir, shown[0].Topic, shown[0].Payload.GetString(), shown[0].T));
        Assert.Equal(("→ robot", 419), (shown[1].Dir, shown[1].Payload.GetProperty("n").GetInt32()));
        Assert.DoesNotContain(shown, entry => entry.Topic.EndsWith("/state"));
        Assert.Contains(log.Recent(80, includeState: true), entry => entry.Topic.EndsWith("/state"));

        for (var index = 0; index < 3 * MqttMessageLog.Capacity; index++) // the robots report every second, nobody sends an order
            log.Add(new MqttMessageEntry(at.AddMinutes(10), "rmms/v1/MED-01/state", $"{{\"n\":{index}}}"));
        Assert.Equal(("rmms/v1/MED-01/event", "rmms/v1/MED-01/order"), (log.Recent(80, includeState: false)[0].Topic, log.Recent(80, includeState: false)[1].Topic));
        var all = log.Recent(5000, includeState: true);
        Assert.Equal(MqttMessageLog.Capacity, all.Count(entry => MqttMessageLog.IsState(entry.Topic)));
        Assert.Equal(3 * MqttMessageLog.Capacity - 1, all[0].ToFrontend().Payload.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task Mqtt_messages_are_a_development_tool_for_the_administrator()
    {
        Assert.Equal(403, (await (await api.LoginAsync("Operator1")).GetAsync("/dev/mqtt-messages")).Status);
        (await (await api.AdminAsync()).GetAsync("/dev/mqtt-messages")).IsProblem(404, "NOT_FOUND");
    }
}
