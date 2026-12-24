using System.Text;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.DataAccess.Entities;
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
