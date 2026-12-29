using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using RobotMissionMS.Api.Imports;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Api.Schedules;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Phiên 6c: recurring schedules on time (E1), COMMAND_DONE and resending, hospital files arriving, toasts.</summary>
[Collection("api")]
public sealed class ScheduleAndCommandTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------- Schedules ----------

    [Fact]
    public async Task A_slot_before_the_start_is_not_run_late_and_a_due_slot_sends_a_waste_trip()
    {
        api.Clock.SetLocal(10, 0);
        var before = await ScheduleAsync("09:30");
        var due = await ScheduleAsync("10:00");
        await Worker().RunOnceAsync(default);

        var runs = await api.DbAsync(db => db.MissionScheduleRuns.AsNoTracking().ToListAsync());
        var run = Assert.Single(runs);
        Assert.Equal((due, ScheduleRunStatus.MissionCreated), (run.ScheduleId, run.Status));
        Assert.DoesNotContain(runs, value => value.ScheduleId == before);
        var trip = await api.DbAsync(db => db.Trips.Include(value => value.Robot).SingleAsync());
        Assert.Equal((TripKind.Waste, TripStatus.Dispatched, "WASTE-01"), (trip.Kind, trip.Status, trip.Robot.RobotCode));
        var order = await api.DbAsync(db => db.RobotCommandOutbox.SingleAsync(value => value.CommandType == "DISPATCH_TRIP"));
        Assert.Equal(order.Id.ToString(), JsonNode.Parse(order.PayloadJson)!["commandId"]!.ToString());
    }

    [Fact]
    public async Task Without_a_robot_the_run_raises_schedule_late_once_and_still_runs_when_a_robot_frees()
    {
        await SetWasteRobotsAsync(RobotState.OnTrip);
        api.Clock.SetLocal(10, 0);
        var worker = Worker();
        await ScheduleAsync("10:00");
        await using var hub = api.Hub(oper.AccessToken);
        var toasts = new ConcurrentQueue<string>();
        hub.On<JsonElement>("toast", item => toasts.Enqueue(item.GetProperty("data").GetProperty("message").GetString()!));
        await hub.StartAsync();
        await hub.InvokeAsync("JoinFloor", "F2");

        await worker.RunOnceAsync(default);
        Assert.Equal(ScheduleRunStatus.WaitingForRobot, await RunStatusAsync());
        api.Clock.Offset += TimeSpan.FromMinutes(16);
        await worker.RunOnceAsync(default);
        await worker.RunOnceAsync(default);
        Assert.Equal(ScheduleRunStatus.Late, await RunStatusAsync());
        var late = Assert.Single(await api.DbAsync(db => db.Alerts.AsNoTracking().Where(value => value.AlertType == "SCHEDULE_LATE").ToListAsync()));
        Assert.Equal(("E1", AlertStatus.Open, IncidentAction.Notify), (late.ScenarioCode, late.Status, late.SuggestedAction));
        Assert.Equal("F2", await api.DbAsync(db => db.Zones.Where(zone => zone.Id == late.ZoneId).Select(zone => zone.Code).SingleAsync()));

        await SetWasteRobotsAsync(RobotState.Available);
        await worker.RunOnceAsync(default);
        Assert.Equal(ScheduleRunStatus.MissionCreated, await RunStatusAsync());
        await WaitAsync(() => toasts.Any(text => text.StartsWith("Tới giờ: WASTE-01 bắt đầu")));
        Assert.Contains(toasts, text => text.Contains("chờ tối đa 15 phút"));
        Assert.Contains(toasts, text => text == $"{late.AlertCode}: Lịch định kỳ quá hạn chờ");
    }

    [Fact]
    public async Task A_round_waits_until_the_battery_lasts_for_all_of_it()
    {
        await SetWasteBatteryAsync(43);   // over the dispatch minimum, but this round of 191 m needs 44 %
        api.Clock.SetLocal(10, 0);
        var worker = Worker();
        await ScheduleAsync("10:00");
        await worker.RunOnceAsync(default);
        Assert.Equal(ScheduleRunStatus.WaitingForRobot, await RunStatusAsync());
        await SetWasteBatteryAsync(44);
        await worker.RunOnceAsync(default);
        Assert.Equal(ScheduleRunStatus.MissionCreated, await RunStatusAsync());
    }

    [Fact]
    public async Task A_run_of_an_earlier_day_expires()
    {
        await SetWasteRobotsAsync(RobotState.OnTrip);
        api.Clock.SetLocal(10, 0);
        var worker = Worker();
        await ScheduleAsync("10:00");
        await worker.RunOnceAsync(default);
        api.Clock.Offset += TimeSpan.FromDays(1);
        await worker.RunOnceAsync(default);
        var run = await api.DbAsync(db => db.MissionScheduleRuns.AsNoTracking().OrderBy(value => value.ScheduledFor).FirstAsync());
        Assert.Equal((ScheduleRunStatus.Cancelled, "EXPIRED"), (run.Status, run.FailureReason));
    }

    // ---------- COMMAND_DONE and resending ----------

    [Fact]
    public async Task Command_done_marks_the_outbox_row_delivered()
    {
        var command = await AddCommandAsync("MED-01", "EXTEND", TimeSpan.Zero, TimeSpan.Zero);
        var store = new RobotLiveStore();
        store.SetRobots(await RobotsAsync());
        var queue = new RobotEventQueue();
        var worker = new RobotEventWorker(api.Services.GetRequiredService<IServiceScopeFactory>(), queue, store,
            api.Services.GetRequiredService<NpgsqlDataSource>(), Options.Create(new MqttOptions { Enabled = true }), NullLogger<RobotEventWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            queue.Enqueue(new RobotEventMessage("MED-02", DateTimeOffset.UtcNow, "COMMAND_DONE", Command: "EXTEND", CommandId: command.ToString()));
            queue.Enqueue(new RobotEventMessage("MED-01", DateTimeOffset.UtcNow, "COMMAND_DONE", Command: "EXTEND", CommandId: command.ToString()));
            await WaitAsync(async () => (await RowAsync(command)).Status == RobotCommandOutboxStatus.Delivered);
            Assert.NotNull((await RowAsync(command)).DeliveredAt);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task An_unconfirmed_command_is_sent_again_then_fails_as_a_fault_or_a_log_line()
    {
        var stop = await AddCommandAsync("MED-02", "STOP", TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
        var extend = await AddCommandAsync("SUP-01", "EXTEND", TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
        var fresh = await AddCommandAsync("MED-01", "CONFIRM", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        var old = await AddCommandAsync("MED-01", "RESUME", TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
        var processor = Outbox(new Publisher(), new RobotLiveStore());

        await processor.ResendUnconfirmedAsync();
        Assert.Equal((RobotCommandOutboxStatus.Pending, 1), ((await RowAsync(stop)).Status, (await RowAsync(stop)).ResendCount));
        Assert.Equal(RobotCommandOutboxStatus.Pending, (await RowAsync(extend)).Status);
        Assert.Equal(RobotCommandOutboxStatus.Sent, (await RowAsync(fresh)).Status);
        Assert.Equal(RobotCommandOutboxStatus.Sent, (await RowAsync(old)).Status);

        // Sent again and still no answer.
        await api.DbAsync(db => db.RobotCommandOutbox.Where(value => value.Id == stop || value.Id == extend)
            .ExecuteUpdateAsync(set => set.SetProperty(value => value.Status, RobotCommandOutboxStatus.Sent).SetProperty(value => value.SentAt, DateTime.UtcNow.AddSeconds(-20))));
        await processor.ResendUnconfirmedAsync();
        Assert.Equal(RobotCommandOutboxStatus.Failed, (await RowAsync(stop)).Status);
        Assert.Equal(RobotCommandOutboxStatus.Failed, (await RowAsync(extend)).Status);
        var fault = await api.DbAsync(db => db.Alerts.AsNoTracking().Include(value => value.Robot).SingleAsync(value => value.AlertType == "FAULT"));
        Assert.Equal("MED-02", fault.Robot!.RobotCode);
        Assert.Equal(RobotState.Error, (await RobotAsync("MED-02")).State);
        var line = await api.DbAsync(db => db.ActivityLogs.AsNoTracking().SingleAsync(value => value.Action == "MQTT_COMMAND_UNCONFIRMED"));
        Assert.Equal("SUP-01 không xác nhận lệnh EXTEND sau 2 lần gửi", line.DisplayText);
        Assert.False(await api.DbAsync(db => db.Alerts.AnyAsync(value => value.Robot!.RobotCode == "SUP-01")));
    }

    [Fact]
    public async Task While_the_broker_is_gone_commands_wait_without_being_given_up()
    {
        var stop = await PendingAsync("MED-02", "STOP");
        var store = new RobotLiveStore();
        var publisher = new Publisher { Down = true };
        var processor = Outbox(publisher, store);
        store.BrokerLost();
        for (var turn = 0; turn < 10; turn++) Assert.False(await processor.ProcessOneAsync());
        await processor.ResendUnconfirmedAsync();
        Assert.Equal((RobotCommandOutboxStatus.Pending, 0), ((await RowAsync(stop)).Status, (await RowAsync(stop)).AttemptCount));
        Assert.False(await api.DbAsync(db => db.Alerts.AnyAsync()));

        (publisher.Down, _) = (false, 0);
        store.BrokerBack();
        Assert.True(await processor.ProcessOneAsync());
        Assert.Equal(RobotCommandOutboxStatus.Sent, (await RowAsync(stop)).Status);
        Assert.Equal(["rmms/v1/MED-02/command"], publisher.Topics);
    }

    [Fact]
    public async Task A_command_that_cannot_be_sent_becomes_an_incident_on_the_screen_or_a_log_line()
    {
        var stop = await PendingAsync("MED-02", "STOP");
        var extend = await PendingAsync("SUP-01", "EXTEND");
        var processor = Outbox(new Publisher { Down = true }, new RobotLiveStore());
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            Assert.False(await api.DbAsync(db => db.Alerts.AnyAsync()));
            await api.DbAsync(db => db.RobotCommandOutbox.ExecuteUpdateAsync(set => set.SetProperty(row => row.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1))));
            while (await processor.ProcessOneAsync()) { }
        }
        Assert.Equal((RobotCommandOutboxStatus.Failed, RobotCommandOutboxStatus.Failed), ((await RowAsync(stop)).Status, (await RowAsync(extend)).Status));
        var shown = Assert.Single((await oper.GetAsync("/incidents")).Body!["items"]!.AsArray())!;
        Assert.Equal(("FAULT", "MED-02"), (shown["type"]!.ToString(), shown["robotId"]!.ToString()));
        var detail = (await oper.GetAsync($"/incidents/{shown["id"]}")).Body!;
        Assert.Contains("Không gửi được lệnh STOP tới MED-02 sau 2 lần", detail["timeline"]!.AsArray().Select(entry => entry!["text"]!.ToString()));
        var line = await api.DbAsync(db => db.ActivityLogs.AsNoTracking().SingleAsync(value => value.Action == "MQTT_COMMAND_FAILED"));
        Assert.Equal("Không gửi được lệnh EXTEND tới SUP-01 sau 2 lần", line.DisplayText);
    }

    [Fact]
    public async Task An_order_is_repeated_as_long_as_its_trip_waits_for_the_robot_and_no_longer()
    {
        Assert.Equal(201, (await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" })).Status);
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        var order = await api.DbAsync(db => db.RobotCommandOutbox.Where(row => row.CommandType == "DISPATCH_TRIP").Select(row => row.Id).SingleAsync());
        var processor = Outbox(new Publisher(), new RobotLiveStore());
        async Task<RobotCommandOutboxStatus> ResendAsync()
        {
            // Sent before the robot was offline for a long time.
            await api.DbAsync(db => db.RobotCommandOutbox.ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RobotCommandOutboxStatus.Sent)
                .SetProperty(row => row.ResendCount, 0).SetProperty(row => row.SentAt, DateTime.UtcNow.AddMinutes(-30)).SetProperty(row => row.CreatedAt, DateTime.UtcNow.AddMinutes(-31))));
            await processor.ResendUnconfirmedAsync();
            return (await RowAsync(order)).Status;
        }
        Assert.Equal(RobotCommandOutboxStatus.Pending, await ResendAsync());
        foreach (var status in new[] { TripStatus.InProgress, TripStatus.Aborted })
        {
            await api.DbAsync(db => db.Trips.ExecuteUpdateAsync(set => set.SetProperty(trip => trip.Status, status)));
            Assert.Equal(RobotCommandOutboxStatus.Sent, await ResendAsync());
        }
    }

    // ---------- Hospital files ----------

    [Fact]
    public async Task A_hospital_file_counts_from_its_arrival_and_is_announced_once()
    {
        var at = DateTime.UtcNow.AddSeconds(30);
        await api.DbAsync(async db =>
        {
            db.HospitalFiles.Add(new HospitalFile { Id = Guid.NewGuid(), FileName = "yeu-cau.xlsx", SenderName = "Khoa Dược", Content = [1], SizeBytes = 1, ContentType = "application/octet-stream", RowCount = 4, ReceivedAt = at });
            await db.SaveChangesAsync();
        });
        Assert.Empty((await oper.GetAsync("/hospital-files")).Body!["items"]!.AsArray());
        var worker = new HospitalFileArrivalWorker(api.Services.GetRequiredService<IServiceScopeFactory>(), api.Services.GetRequiredService<IOperationsRealtimePublisher>(),
            api.Services.GetRequiredService<IToastPublisher>(), api.Clock, api.Services.GetRequiredService<HospitalFileFloors>(), NullLogger<HospitalFileArrivalWorker>.Instance);
        await using var hub = api.Hub(oper.AccessToken);
        var events = new ConcurrentQueue<string>();
        hub.On<JsonElement>("import.received", item => events.Enqueue(item.GetProperty("data").GetProperty("fileName").GetString()!));
        hub.On<JsonElement>("toast", item => events.Enqueue(item.GetProperty("data").GetProperty("message").GetString()!));
        await hub.StartAsync();

        await worker.RunOnceAsync(default);
        api.Clock.Offset += TimeSpan.FromMinutes(1);
        await worker.RunOnceAsync(default);
        await worker.RunOnceAsync(default);
        await WaitAsync(() => events.Count >= 2);
        await Task.Delay(300);
        Assert.Equal(["yeu-cau.xlsx", "Bệnh viện gửi file mới: yeu-cau.xlsx (Khoa Dược, 4 dòng)"], events);
    }

    [Fact]
    public async Task Only_the_floor_a_hospital_file_is_for_is_told()
    {
        var third = await api.DbAsync(db => db.Locations.Where(location => location.Zone.Code == "F3" && location.Kind == LocationKind.Dept && location.IsActive).Select(location => location.Code).FirstAsync());
        var content = ImportTests.Book(["", third, "TH-NACL", 5, "Thường", "", ""]);
        await api.DbAsync(async db =>
        {
            db.HospitalFiles.Add(new HospitalFile { Id = Guid.NewGuid(), FileName = "tang-3.xlsx", SenderName = "Khoa Dược", Content = content, SizeBytes = content.Length, ContentType = "application/octet-stream", RowCount = 1, ReceivedAt = DateTime.UtcNow.AddSeconds(30) });
            await db.SaveChangesAsync();
        });
        var worker = new HospitalFileArrivalWorker(api.Services.GetRequiredService<IServiceScopeFactory>(), api.Services.GetRequiredService<IOperationsRealtimePublisher>(),
            api.Services.GetRequiredService<IToastPublisher>(), api.Clock, api.Services.GetRequiredService<HospitalFileFloors>(), NullLogger<HospitalFileArrivalWorker>.Instance);
        var heard = new ConcurrentQueue<string>();
        await using var second = api.Hub(oper.AccessToken);
        await using var upstairs = api.Hub((await api.LoginAsync("Operator2")).AccessToken);
        foreach (var (hub, floor) in new[] { (second, "F2"), (upstairs, "F3") })
        {
            hub.On<JsonElement>("toast", item => heard.Enqueue($"{floor}: {item.GetProperty("data").GetProperty("message").GetString()}"));
            hub.On<JsonElement>("import.received", _ => heard.Enqueue($"{floor}: import.received"));
            await hub.StartAsync();
            await hub.InvokeAsync("JoinFloor", floor);
        }
        api.Clock.Offset += TimeSpan.FromMinutes(1);
        await worker.RunOnceAsync(default);
        await WaitAsync(() => heard.Count >= 2);
        await Task.Delay(300);
        Assert.Equal(["F3: import.received", "F3: Bệnh viện gửi file mới: tang-3.xlsx (Khoa Dược, 1 dòng)"], heard);
    }

    // ---------- Helpers ----------

    private ScheduleWorker Worker() => new(api.Services.GetRequiredService<IServiceScopeFactory>(), api.Clock, NullLogger<ScheduleWorker>.Instance);

    private async Task<Guid> ScheduleAsync(string time)
    {
        var stops = await api.DbAsync(db => db.Locations.Where(value => value.Zone.Code == "F2" && value.Kind == LocationKind.WastePoint && value.IsActive)
            .OrderByDescending(value => value.Code).Select(value => value.Code).Take(2).ToListAsync());
        var reply = await oper.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F2", time, stops });
        Assert.Equal(201, reply.Status);
        Assert.Equal(stops, reply.Body!["schedule"]!["stops"]!.AsArray().Select(stop => stop!.ToString()));
        var code = reply.Body["schedule"]!["id"]!.ToString();
        Assert.Equal(stops, (await oper.GetAsync("/schedules")).Body!["items"]!.AsArray().Single(item => item!["id"]!.ToString() == code)!["stops"]!.AsArray().Select(stop => stop!.ToString()));
        return await api.DbAsync(db => db.MissionSchedules.Where(value => value.ScheduleCode == code).Select(value => value.Id).SingleAsync());
    }

    private Task SetWasteRobotsAsync(RobotState state) =>
        api.DbAsync(db => db.Robots.Where(value => value.RobotType.TypeCode == "WASTE_CART").ExecuteUpdateAsync(set => set.SetProperty(value => value.State, state)));

    private Task SetWasteBatteryAsync(int battery) =>
        api.DbAsync(db => db.Robots.Where(value => value.RobotType.TypeCode == "WASTE_CART").ExecuteUpdateAsync(set => set.SetProperty(value => value.Battery, battery)));

    private Task<ScheduleRunStatus> RunStatusAsync() => api.DbAsync(db => db.MissionScheduleRuns.Select(value => value.Status).SingleAsync());

    private async Task<Guid> AddCommandAsync(string robot, string type, TimeSpan created, TimeSpan sent)
    {
        var now = DateTime.UtcNow;
        var row = RobotCommands.Create(await RobotAsync(robot), type, now - created);
        (row.Status, row.SentAt, row.CreatedAt) = (RobotCommandOutboxStatus.Sent, now - sent, now - created);
        await api.DbAsync(async db => { db.RobotCommandOutbox.Add(row); await db.SaveChangesAsync(); });
        return row.Id;
    }

    private async Task<Guid> PendingAsync(string robot, string type)
    {
        var row = RobotCommands.Create(await RobotAsync(robot), type, DateTime.UtcNow.AddSeconds(-1));
        await api.DbAsync(async db => { db.RobotCommandOutbox.Add(row); await db.SaveChangesAsync(); });
        return row.Id;
    }

    private RobotCommandOutboxProcessor Outbox(IRobotCommandPublisher publisher, RobotLiveStore store) => new(api.Services.GetRequiredService<IServiceScopeFactory>(), publisher, store,
        Options.Create(new MqttOptions { Enabled = true, AckTimeoutSeconds = 10, MaxResends = 1, MaxAttempts = 2 }), NullLogger<RobotCommandOutboxProcessor>.Instance);

    private Task<RobotCommandOutbox> RowAsync(Guid id) => api.DbAsync(db => db.RobotCommandOutbox.AsNoTracking().SingleAsync(value => value.Id == id));
    private Task<Robot> RobotAsync(string code) => api.DbAsync(db => db.Robots.AsNoTracking().SingleAsync(value => value.RobotCode == code));

    private async Task<IReadOnlyList<RobotListItemResponse>> RobotsAsync() =>
        (await api.ServiceAsync<IRobotService, RobotListResult>(service => service.GetRobotsAsync(new RobotListQuery(), null))).Response!;

    private static async Task WaitAsync(Func<bool> probe) => await WaitAsync(() => Task.FromResult(probe()));

    private static async Task WaitAsync(Func<Task<bool>> probe, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await probe())
        {
            if (DateTime.UtcNow > until) Assert.Fail("timed out");
            await Task.Delay(100);
        }
    }

    private sealed class Publisher : IRobotCommandPublisher
    {
        public bool Down { get; set; }
        public List<string> Topics { get; } = [];
        public Task PublishAsync(string topic, string payloadJson, CancellationToken cancellationToken)
        {
            if (Down) throw new InvalidOperationException("The broker does not answer.");
            Topics.Add(topic);
            return Task.CompletedTask;
        }
    }
}
