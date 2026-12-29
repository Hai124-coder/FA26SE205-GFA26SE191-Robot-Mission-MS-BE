using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Phiên 7d, SC-19: pgMHist tabs and counts, the search, and mTimeline built from the status history and the trip stops.</summary>
[Collection("api")]
public sealed class TaskHistoryTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_delivery_confirmed_by_the_sensor_shows_every_step_in_order()
    {
        var code = await AddAsync();
        var trip = await ReleaseAsync();
        var mission = trip.Missions.Single().Id;
        await ApplyAsync(trip, TripExecutionEventType.Started);
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, 2, mission);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        await ApplyAsync(trip, TripExecutionEventType.Completed);

        var name = await api.DbAsync(db => db.Users.Where(user => user.Username == "Operator1").Select(user => user.FullName).SingleAsync());
        Assert.Equal([
            ("Tạo nhiệm vụ (PENDING)", name), ("Phát lệnh cho MED-01 (ASSIGNED)", "ngăn 1"), ("Đã xếp vào ngăn, robot rời điểm lấy (IN_PROGRESS)", ""),
            ("Robot tới khoa, mở ngăn", ""), ("Cảm biến báo ngăn trống (COMPLETED)", "ngăn 1")
        ], await TimelineAsync(code));

        var history = (await oper.GetAsync("/tasks?view=history")).Body!;
        Assert.Equal("all", history["tab"]!.ToString());
        Assert.Equal((1, 1, 0), (Count(history, "all"), Count(history, "COMPLETED"), Count(history, "DELIVERY_FAILED")));
        var row = Assert.Single(history["items"]!.AsArray())!;
        Assert.Equal((code, "COMPLETED", "Hoàn thành", "MED-01", "Phòng thuốc"),
            (row["id"]!.ToString(), row["status"]!.ToString(), row["statusLabel"]!.ToString(), row["robotId"]!.ToString(), row["pickupName"]!.ToString()));
        Assert.Matches(@"^\d\d:\d\d$", row["doneAt"]!.ToString());
        Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}-", history.ToJsonString());
    }

    [Fact]
    public async Task A_failed_delivery_sent_again_keeps_the_failure_the_return_and_the_choice_of_the_operator()
    {
        var code = await AddAsync();
        var trip = await ReleaseAsync();
        var mission = trip.Missions.Single().Id;
        var cancelled = await AddAsync();
        var waiting = await AddAsync();
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{cancelled}/cancel", new { reason = "Khoa báo không cần nữa" })).Status);
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.DeliveryFailed, 2, mission);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        var back = await api.DbAsync(db => db.TripStops.Where(value => value.TripId == trip.Id && value.Action == DataAccess.Enums.TripStopAction.Return).Select(value => value.Seq).SingleAsync());
        await ApplyAsync(trip, TripExecutionEventType.Arrived, back);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, back);
        await ApplyAsync(trip, TripExecutionEventType.Completed);
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{code}/redeliver")).Status);

        var steps = (await TimelineAsync(code)).Select(step => step.Text).ToList();
        Assert.Equal(["Tạo nhiệm vụ (PENDING)", "Phát lệnh cho MED-01 (ASSIGNED)", "Đã xếp vào ngăn, robot rời điểm lấy (IN_PROGRESS)", "Robot tới khoa, mở ngăn",
            "Giao không thành công (DELIVERY_FAILED)", "Hàng đã về điểm lấy", "Operator chọn giao lại (RESCHEDULED)"], steps);
        Assert.Equal(("Huỷ (CANCELLED)", "Khoa báo không cần nữa"), (await TimelineAsync(cancelled))[^1]);

        var history = (await oper.GetAsync("/tasks?view=history&tab=DELIVERY_FAILED")).Body!;
        Assert.Equal((2, 1, 1, 1, 0), (Count(history, "all"), Count(history, "DELIVERY_FAILED"), Count(history, "RESCHEDULED"), Count(history, "CANCELLED"), Count(history, "sched")));
        var row = Assert.Single(history["items"]!.AsArray())!;
        Assert.Equal((code, "RESCHEDULED", "Chờ giao lại", 1), (row["id"]!.ToString(), row["status"]!.ToString(), row["statusLabel"]!.ToString(), (int)row["failCount"]!));
        Assert.Null(row["doneAt"]);
        var gone = Assert.Single((await oper.GetAsync("/tasks?view=history&tab=CANCELLED")).Body!["items"]!.AsArray())!;
        Assert.Equal((cancelled, "Khoa báo không cần nữa", "—"), (gone["id"]!.ToString(), gone["cancelReason"]!.ToString(), gone["doneAt"]?.ToString() ?? "—"));
        Assert.DoesNotContain((await oper.GetAsync("/tasks?view=history")).Body!["items"]!.AsArray(), item => item!["id"]!.ToString() == waiting);

        var item = await api.DbAsync(db => db.Missions.Where(value => value.MissionCode == code).Select(value => value.ItemNameSnapshot!).SingleAsync());
        Assert.Equal(2, Count((await oper.GetAsync($"/tasks?view=history&q={Uri.EscapeDataString(item.ToLowerInvariant())}")).Body!, "all"));
        Assert.Equal(1, Count((await oper.GetAsync($"/tasks?view=history&q={code}")).Body!, "all"));
        Assert.Equal(0, Count((await oper.GetAsync("/tasks?view=history&from=2020-01-01&to=2020-01-02")).Body!, "all"));
        (await oper.GetAsync("/tasks?view=history&from=2026-12-06&to=2026-12-01")).IsProblem(400, "VALIDATION");
    }

    [Fact]
    public async Task A_row_of_another_day_carries_its_date_and_is_found_by_the_day_filter()
    {
        var code = await AddAsync();
        var trip = await ReleaseAsync();
        await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 1);
        await ApplyAsync(trip, TripExecutionEventType.Arrived, 2);
        await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, 2, trip.Missions.Single().Id);
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, 2);
        await ApplyAsync(trip, TripExecutionEventType.Completed);
        var ofToday = await AddAsync();
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{ofToday}/cancel", new { reason = "Khoa báo không cần nữa" })).Status);
        await api.DbAsync(async db =>
        {
            await db.Missions.Where(value => value.MissionCode == code).ExecuteUpdateAsync(set => set
                .SetProperty(value => value.CreatedAt, value => value.CreatedAt.AddDays(-1)).SetProperty(value => value.CompletedAt, value => value.CompletedAt!.Value.AddDays(-1)));
            await db.Trips.Where(value => value.Id == trip.Id).ExecuteUpdateAsync(set => set.SetProperty(value => value.CreatedAt, value => value.CreatedAt.AddDays(-1))
                .SetProperty(value => value.DispatchedAt, value => value.DispatchedAt!.Value.AddDays(-1)).SetProperty(value => value.CompletedAt, value => value.CompletedAt!.Value.AddDays(-1)));
            await db.ActivityLogs.Where(value => value.TargetObject == $"Trip:{trip.Id:D}").ExecuteUpdateAsync(set => set.SetProperty(value => value.Timestamp, value => value.Timestamp.AddDays(-1)));
        });
        var yesterday = VietnamTime.Local(DateTime.UtcNow.AddDays(-1));
        var dated = $"^{yesterday:dd'/'MM} [0-2][0-9]:[0-5][0-9]$";
        const string clock = "^[0-2][0-9]:[0-5][0-9]$";

        Assert.Equal(ofToday, Assert.Single((await oper.GetAsync("/tasks?view=history")).Body!["items"]!.AsArray())!["id"]!.ToString());
        var row = Assert.Single((await oper.GetAsync($"/tasks?view=history&from={yesterday:yyyy-MM-dd}&to={yesterday:yyyy-MM-dd}")).Body!["items"]!.AsArray())!;
        Assert.Equal(code, row["id"]!.ToString());
        Assert.Matches(dated, row["createdAt"]!.ToString());
        Assert.Matches(dated, row["doneAt"]!.ToString());
        Assert.Equal(1, Count((await oper.GetAsync($"/tasks?view=history&from={yesterday:yyyy-MM-dd}&q={code}")).Body!, "all"));
        Assert.Matches(dated, (await oper.GetAsync($"/tasks/{code}/timeline")).Body!["items"]![0]!["t"]!.ToString());

        var ended = Assert.Single((await oper.GetAsync("/trips")).Body!["finished"]!.AsArray())!;
        Assert.Matches(dated, ended["start"]!.ToString());
        Assert.Matches(dated, ended["end"]!.ToString());
        var log = (await (await api.LoginAsync("Supervisor1")).GetAsync("/logs")).Body!["items"]!.AsArray();
        Assert.Contains(log, line => System.Text.RegularExpressions.Regex.IsMatch(line!["t"]!.ToString(), dated));
        Assert.Matches(clock, log[0]!["t"]!.ToString());
    }

    [Fact]
    public async Task The_log_says_why_a_mission_was_cancelled()
    {
        var (first, second) = (await AddAsync(), await AddAsync());
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{first}/cancel", new { reason = "Khoa báo không cần nữa" })).Status);
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{second}/cancel", new { reason = new string('a', 1000) })).Status); // as long as the column of the log
        var lines = (await (await api.LoginAsync("Supervisor1")).GetAsync("/logs?act=Huỷ nhiệm vụ")).Body!["items"]!.AsArray().Select(line => line!["obj"]!.ToString()).ToList();
        Assert.Equal(2, lines.Count);
        Assert.StartsWith($"Operator huỷ {second}: aaa", lines[0]);
        Assert.Equal($"Operator huỷ {first}: Khoa báo không cần nữa", lines[1]);
    }

    [Fact]
    public async Task Another_floor_cannot_read_the_history_or_the_timeline()
    {
        var code = await AddAsync();
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{code}/cancel", new { reason = "Thử" })).Status);
        var other = await api.LoginAsync("Operator2");
        (await other.GetAsync($"/tasks/{code}/timeline")).IsProblem(403, "FLOOR_FORBIDDEN");
        Assert.Equal(0, Count((await other.GetAsync("/tasks?view=history")).Body!, "all"));
        Assert.Equal(1, Count((await (await api.LoginAsync("Supervisor1")).GetAsync("/tasks?view=history")).Body!, "all"));
        (await oper.GetAsync("/tasks/NV-999999/timeline")).IsProblem(404, "NOT_FOUND", "Nhiệm vụ không còn");
    }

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

    private async Task ApplyAsync(Trip trip, TripExecutionEventType type, int? stop = null, Guid? mission = null) =>
        Assert.True((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service =>
            service.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, DateTimeOffset.UtcNow, stop, mission)))).IsSuccess, type.ToString());

    private async Task<List<(string Text, string Detail)>> TimelineAsync(string code)
    {
        var reply = await oper.GetAsync($"/tasks/{code}/timeline");
        Assert.Equal(200, reply.Status);
        var items = reply.Body!["items"]!.AsArray();
        Assert.All(items, item => Assert.Matches(@"^\d\d:\d\d$", item!["t"]!.ToString()));
        return items.Select(item => (item!["text"]!.ToString(), item["detail"]!.ToString())).ToList();
    }

    private static int Count(JsonNode history, string tab) => (int)history["tabs"]!.AsArray().Single(value => value!["key"]!.ToString() == tab)!["count"]!;
}
