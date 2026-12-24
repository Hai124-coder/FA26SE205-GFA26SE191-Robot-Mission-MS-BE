using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Phiên 7d, SC-15: saveSched, schedToggle, schedRun of engine.js by schedule code, with the floor of the Operator.</summary>
[Collection("api")]
public sealed class ScheduleApiTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_schedule_is_checked_like_saveSched_and_gets_the_points_of_its_floor()
    {
        (await oper.PostAsync("/schedules", new { missionType = "MEDICINE_DELIVERY", floor = "F2", time = "07:00" })).IsProblem(400, "SCHEDULES_INVALID_REQUEST", "Chọn loại nhiệm vụ chạy theo lịch");
        (await oper.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F9", time = "07:00" })).IsProblem(400, "SCHEDULES_INVALID_REQUEST", "Chọn tầng");
        (await oper.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F2", time = "25:00" })).IsProblem(400, "SCHEDULES_INVALID_REQUEST", "Chọn giờ chạy");
        (await oper.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F2", time = "07:00", recurrence = new[] { 8 } })).IsProblem(400, "SCHEDULES_INVALID_REQUEST");
        (await oper.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F3", time = "07:00" })).IsProblem(403, "FLOOR_FORBIDDEN");
        (await (await api.LoginAsync("Supervisor1")).PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F2", time = "07:00" })).IsProblem(403, "FORBIDDEN");

        var daily = await oper.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F2", time = "7:05" });
        Assert.Equal(201, daily.Status);
        var schedule = daily.Body!["schedule"]!;
        Assert.Equal(("Gom rác", "WASTE_CART", "F2", "WASTE-01", "07:05", "Hằng ngày", "—", true),
            (S(schedule, "typeName"), S(schedule, "robotType"), S(schedule, "floor"), S(schedule, "robot"), S(schedule, "time"), S(schedule, "rec"), S(schedule, "last"),
                schedule["on"]!.GetValue<bool>()));
        Assert.Empty(daily.Body["messages"]!.AsArray());
        var stops = schedule["stops"]!.AsArray().Select(stop => stop!.ToString()).ToList();
        var points = await api.DbAsync(db => db.Locations.CountAsync(value => value.Zone.Code == "F2" && value.Kind == LocationKind.WastePoint && value.IsActive));
        Assert.Equal((points + 1, "F2-WASTE"), (stops.Count, stops[^1]));
        Assert.DoesNotContain(stops.SkipLast(1), stop => !stop.StartsWith("F2-WP", StringComparison.Ordinal));

        var weekly = (await oper.PostAsync("/schedules", new { missionType = "CORRIDOR_CLEANING", floor = "F2", time = "20:00", recurrence = new[] { 5, 1, 3 } })).Body!["schedule"]!;
        Assert.Equal(("Hằng tuần · T2, T4, T6", "CLEAN-01"), (S(weekly, "rec"), S(weekly, "robot")));
        Assert.True(Number(S(weekly, "id")) > Number(S(schedule, "id")));
        Assert.Contains(await api.DbAsync(db => db.ActivityLogs.Where(value => value.Action == "SCHEDULE_CREATED").Select(value => value.DisplayText).ToListAsync()),
            text => text == $"Tạo lịch {S(schedule, "id")} · Gom rác F2 · 07:05");
    }

    [Fact]
    public async Task A_floor_without_a_robot_of_the_type_gets_the_schedule_with_a_warning()
    {
        var wasteRobots = await api.DbAsync(db => db.Robots.Where(value => value.RobotType.TypeCode == "WASTE_CART" && value.Zone.Code == "F2").Select(value => value.Id).ToListAsync());
        var f3 = await api.DbAsync(db => db.Zones.Where(value => value.Code == "F3").Select(value => value.Id).SingleAsync());
        var f2 = await api.DbAsync(db => db.Zones.Where(value => value.Code == "F2").Select(value => value.Id).SingleAsync());
        await api.DbAsync(db => db.Robots.Where(value => wasteRobots.Contains(value.Id)).ExecuteUpdateAsync(set => set.SetProperty(value => value.ZoneId, f3)));
        try
        {
            var reply = await oper.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F2", time = "07:00" });
            Assert.Equal(201, reply.Status);
            Assert.Null(reply.Body!["schedule"]!["robot"]);
            var message = Assert.Single(reply.Body["messages"]!.AsArray())!;
            Assert.Equal(("Tầng F2 chưa có robot xe gom rác, lịch sẽ chờ", "crit"), (S(message, "message"), S(message, "kind")));
        }
        finally
        {
            await api.DbAsync(db => db.Robots.Where(value => wasteRobots.Contains(value.Id)).ExecuteUpdateAsync(set => set.SetProperty(value => value.ZoneId, f2)));
        }
    }

    [Fact]
    public async Task Toggle_update_and_delete_go_by_code_on_the_floor_of_the_operator()
    {
        var code = await CreateAsync("WASTE_COLLECTION", "07:00");
        var off = await oper.PatchAsync($"/schedules/{code}/status", new { active = false });
        Assert.Equal((200, false, true), (off.Status, off.Body!["schedule"]!["on"]!.GetValue<bool>(), off.Body["changed"]!.GetValue<bool>()));
        Assert.False((await oper.PatchAsync($"/schedules/{code}/status", new { isActive = false })).Body!["changed"]!.GetValue<bool>());
        Assert.False(Find(await oper.GetAsync("/schedules"), code)["on"]!.GetValue<bool>());
        Assert.Equal("Tắt lịch", (await (await api.AdminAsync()).GetAsync("/logs")).Body!["items"]!.AsArray().Select(item => S(item!, "act")).First(act => act.Contains("lịch")));

        var moved = await oper.PutAsync($"/schedules/{code}", new { missionType = "WASTE_COLLECTION", floor = "F2", time = "08:30", recurrence = new[] { 2 } });
        Assert.Equal(("08:30", "Hằng tuần · T3", true), (S(moved.Body!["schedule"]!, "time"), S(moved.Body["schedule"]!, "rec"), moved.Body["changed"]!.GetValue<bool>()));
        Assert.False((await oper.PutAsync($"/schedules/{code}", new { missionType = "WASTE_COLLECTION", floor = "F2", time = "08:30", recurrence = new[] { 2 } })).Body!["changed"]!.GetValue<bool>());

        (await (await api.LoginAsync("Operator2")).PatchAsync($"/schedules/{code}/status", new { active = true })).IsProblem(403, "FLOOR_FORBIDDEN");
        (await oper.PatchAsync("/schedules/LD-9999/status", new { active = true })).IsProblem(404, "SCHEDULES_NOT_FOUND", "Không tìm thấy lịch định kỳ");
        Assert.Equal(204, (await oper.DeleteAsync($"/schedules/{code}")).Status);
        Assert.DoesNotContain((await oper.GetAsync("/schedules")).Body!["items"]!.AsArray(), item => S(item!, "id") == code);
        (await oper.DeleteAsync($"/schedules/{code}")).IsProblem(404, "SCHEDULES_NOT_FOUND");
    }

    [Fact]
    public async Task Run_now_starts_at_once_waits_for_a_busy_robot_and_says_why_it_does_not_run()
    {
        var waste = await CreateAsync("WASTE_COLLECTION", "07:00");
        var started = await oper.PostAsync($"/schedules/{waste}/run");
        Assert.Equal(200, started.Status);
        Assert.Equal("Chạy thử: WASTE-01 bắt đầu gom rác F2", S(Assert.Single(started.Body!["messages"]!.AsArray())!, "message"));
        Assert.EndsWith(" · đang chạy", S(started.Body["schedule"]!, "last"));
        var trip = await api.DbAsync(db => db.Trips.Include(value => value.Robot).SingleAsync());
        Assert.Equal((TripKind.Waste, "WASTE-01"), (trip.Kind, trip.Robot.RobotCode));
        var mission = await api.DbAsync(db => db.Missions.SingleAsync());
        Assert.Matches("^NV-[0-9]+$", mission.MissionCode);
        Assert.Equal($"Từ lịch {waste}", mission.Note);
        var created = (await oper.GetAsync($"/tasks/{mission.MissionCode}/timeline")).Body!["items"]![0]!;
        Assert.Equal(("Tạo nhiệm vụ (PENDING)", $"sinh từ lịch {waste}"), (S(created, "text"), S(created, "detail")));

        var waiting = await oper.PostAsync($"/schedules/{waste}/run");
        Assert.Equal($"Lịch {waste}: WASTE-01 chưa sẵn sàng, chờ tối đa 15 phút", S(Assert.Single(waiting.Body!["messages"]!.AsArray())!, "message"));
        Assert.EndsWith(" · chờ robot (tối đa 15 phút)", S(waiting.Body["schedule"]!, "last"));
        (await oper.PostAsync($"/schedules/{waste}/run")).IsProblem(409, "SCHEDULES_RUN_IN_PROGRESS");
        (await oper.DeleteAsync($"/schedules/{waste}")).IsProblem(409, "SCHEDULES_HAS_OPEN_RUN");

        var cleaning = await CreateAsync("CORRIDOR_CLEANING", "09:00");
        var admin = await api.AdminAsync();
        Assert.Equal(200, (await admin.PatchAsync("/mission-types/CORRIDOR_CLEANING/status", new { active = false })).Status);
        try
        {
            var disabled = await oper.PostAsync($"/schedules/{cleaning}/run");
            var message = Assert.Single(disabled.Body!["messages"]!.AsArray())!;
            Assert.Equal(($"Loại “Lau hành lang” đang tắt, lịch {cleaning} không chạy", "crit"), (S(message, "message"), S(message, "kind")));
            Assert.EndsWith(" · không chạy (loại nhiệm vụ đang tắt)", S(disabled.Body["schedule"]!, "last"));
            Assert.False(disabled.Body["schedule"]!["typeEnabled"]!.GetValue<bool>());
        }
        finally
        {
            Assert.Equal(200, (await admin.PatchAsync("/mission-types/CORRIDOR_CLEANING/status", new { active = true })).Status);
        }
        Assert.Equal(1, await api.DbAsync(db => db.Trips.CountAsync()));
    }

    [Theory]
    [InlineData("EXPIRED", "không chạy (hết ngày, chưa có robot)")]
    [InlineData("Demo: the slot had passed when the demo data was created.", "không chạy (đã qua giờ khi nạp dữ liệu mẫu)")]
    public async Task A_cancelled_run_says_whether_the_day_ended_or_its_time_was_already_over(string reason, string text)
    {
        var waste = await CreateAsync("WASTE_COLLECTION", "07:00");
        await oper.PostAsync($"/schedules/{waste}/run");
        await api.DbAsync(db => db.MissionScheduleRuns.ExecuteUpdateAsync(set => set
            .SetProperty(run => run.Status, ScheduleRunStatus.Cancelled).SetProperty(run => run.FailureReason, reason)));
        var schedule = (await oper.GetAsync("/schedules")).Body!["items"]!.AsArray().Single(item => S(item!, "id") == waste)!;
        Assert.EndsWith($" · {text}", S(schedule, "last"));
    }

    [Fact]
    public async Task An_operator_sees_its_floor_and_a_supervisor_every_floor()
    {
        var f2 = await CreateAsync("WASTE_COLLECTION", "07:00");
        var other = await api.LoginAsync("Operator2");
        var created = await other.PostAsync("/schedules", new { missionType = "WASTE_COLLECTION", floor = "F3", time = "07:00" });
        Assert.Equal(201, created.Status);
        var f3 = S(created.Body!["schedule"]!, "id");

        Assert.Equal([f2], Ids(await oper.GetAsync("/schedules?floor=F3")));
        var supervisor = await api.LoginAsync("Supervisor1");
        Assert.Equal([f2, f3], Ids(await supervisor.GetAsync("/schedules")));
        Assert.Equal([f3], Ids(await supervisor.GetAsync("/schedules?floor=F3")));
        Assert.DoesNotContain("-", Ids(await supervisor.GetAsync("/schedules")).Select(id => id.Length > 10 ? "-" : id));
    }

    private async Task<string> CreateAsync(string type, string time)
    {
        var reply = await oper.PostAsync("/schedules", new { missionType = type, floor = "F2", time });
        Assert.Equal(201, reply.Status);
        return S(reply.Body!["schedule"]!, "id");
    }

    private static JsonNode Find(ApiReply reply, string code) => reply.Body!["items"]!.AsArray().Single(item => S(item!, "id") == code)!;
    private static List<string> Ids(ApiReply reply) => reply.Body!["items"]!.AsArray().Select(item => S(item!, "id")).ToList();
    private static string S(JsonNode node, string name) => node[name]?.ToString() ?? string.Empty;
    private static int Number(string code) => int.Parse(code[3..]);
}
