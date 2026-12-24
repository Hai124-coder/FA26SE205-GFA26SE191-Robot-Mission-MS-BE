using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using Xunit;

namespace RobotMissionMS.Tests;

[Collection("api")]
public sealed class ErrorAndConnectionTests(ApiFixture api)
{
    [Fact]
    public async Task An_unexpected_error_does_not_reveal_anything()
    {
        const string key = "Pickup.LoadingSeconds";
        var oper = await api.LoginAsync("Operator1");
        await api.DbAsync(db => db.SystemSettings.Where(setting => setting.Key == key).ExecuteUpdateAsync(set => set.SetProperty(setting => setting.Value, "hỏng")));
        try
        {
            var reply = await oper.GetAsync("/config");
            reply.IsProblem(500, "INTERNAL_ERROR", "Máy chủ gặp lỗi. Hãy thử lại, nếu vẫn lỗi thì báo Administrator.");
            Assert.DoesNotContain(key, reply.Body!.ToJsonString());
            Assert.DoesNotContain("xception", reply.Body.ToJsonString());
        }
        finally
        {
            await api.DbAsync(db => db.SystemSettings.Where(setting => setting.Key == key).ExecuteUpdateAsync(set => set.SetProperty(setting => setting.Value, "60")));
        }
    }

    [Fact]
    public async Task Values_of_the_wrong_type_are_explained_in_vietnamese()
    {
        var supervisor = await api.LoginAsync("Supervisor1");
        var dates = await supervisor.GetAsync("/reports/operations?from=2026-13-40&to=abc");
        dates.IsProblem(400, "VALIDATION", "Dữ liệu gửi lên không hợp lệ");
        Assert.Equal(("Giá trị '2026-13-40' không hợp lệ", "Giá trị 'abc' không hợp lệ"),
            (dates.Body!["errors"]!["from"]![0]!.ToString(), dates.Body["errors"]!["to"]![0]!.ToString()));

        var oper = await api.LoginAsync("Operator1");
        var json = await oper.PostAsync("/requests", new { department = 5, itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" });
        json.IsProblem(400, "VALIDATION", "Dữ liệu gửi lên không hợp lệ");
        var sentences = json.Body!["errors"]!.AsObject().SelectMany(field => field.Value!.AsArray().Select(text => text!.ToString())).ToList();
        Assert.Contains("Sai kiểu dữ liệu hoặc JSON không đúng dạng", sentences);
        Assert.DoesNotContain(sentences, text => text.StartsWith("The ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_day_of_a_filter_is_a_day_of_the_hospital()
    {
        // 23:30 on 05/05 and 00:30 on 06/05 in Vietnam: the same day in UTC.
        await api.DbAsync(async db =>
        {
            db.ActivityLogs.AddRange(new[] { 16.5, 17.5 }.Select(hour => new ActivityLog
            {
                Action = "NIGHT_SHIFT", TargetObject = $"hour {hour:0}", DisplayText = $"ca đêm {hour:0}", EventKind = "info",
                Timestamp = new DateTime(2020, 5, 5, 0, 0, 0, DateTimeKind.Utc).AddHours(hour)
            }));
            await db.SaveChangesAsync();
        });
        var supervisor = await api.LoginAsync("Supervisor1");
        async Task<int> Lines(string range) => (int)(await supervisor.GetAsync($"/logs?{range}")).Body!["total"]!;
        Assert.Equal(1, await Lines("from=2020-05-05&to=2020-05-05"));
        Assert.Equal(1, await Lines("from=2020-05-06&to=2020-05-06"));
        Assert.Equal(2, await Lines("from=2020-05-05&to=2020-05-06"));
        Assert.Equal(1, await Lines("from=2020-05-05T00:00:00Z&to=2020-05-05T17:00:00Z"));
        var csv = System.Text.Encoding.UTF8.GetString(await supervisor.DownloadAsync("/logs/export?from=2020-05-05&to=2020-05-05"));
        Assert.Contains("2020-05-05 23:30:00", csv);
        Assert.DoesNotContain("2020-05-06", csv);
        (await supervisor.GetAsync("/logs?from=2020-05-06&to=2020-05-05")).IsProblem(400, "ACTIVITY_LOG_INVALID_QUERY");
    }

    [Theory]
    [InlineData("/logs"), InlineData("/tasks"), InlineData("/plans"), InlineData("/trips"), InlineData("/charging-sessions")]
    public async Task Every_list_takes_days(string path)
    {
        var supervisor = await api.LoginAsync("Supervisor1");
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        async Task<int> Total(string range)
        {
            var reply = await supervisor.GetAsync($"{path}?{range}");
            Assert.Equal(200, reply.Status);
            return (int?)reply.Body!["total"] ?? 0;                  // /plans and /trips have no total
        }
        Assert.Equal(await Total(string.Empty), await Total($"from={today:yyyy-MM-dd}") + await Total($"to={today.AddDays(-1):yyyy-MM-dd}"));
    }

    [Theory]
    [InlineData("lock"), InlineData("delete")]
    public async Task Locking_or_deleting_an_account_closes_its_connections(string how)
    {
        var name = await api.AddOperatorAsync();
        var client = await api.LoginAsync(name);
        await using var hub = api.Hub(client.AccessToken);
        await using var second = api.Hub(client.AccessToken);
        await using var bystander = api.Hub((await api.LoginAsync("Operator1")).AccessToken);
        var closed = Task.WhenAll(Closed(hub), Closed(second));
        var untouched = Closed(bystander);
        await hub.StartAsync();
        await second.StartAsync();
        await bystander.StartAsync();
        await hub.InvokeAsync("JoinFloor", "F2");

        var admin = await api.AdminAsync();
        var reply = how == "lock" ? await admin.PatchAsync($"/users/{name}/status", new { active = false }) : await admin.DeleteAsync($"/users/{name}");
        Assert.Equal(200, reply.Status);
        await closed.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.False(untouched.IsCompleted);
        await using var again = api.Hub(client.AccessToken);
        await Assert.ThrowsAnyAsync<Exception>(() => again.StartAsync());
    }

    [Fact]
    public async Task Other_changes_keep_the_connection()
    {
        var name = await api.AddOperatorAsync();
        await using var hub = api.Hub((await api.LoginAsync(name)).AccessToken);
        var closed = Closed(hub);
        await hub.StartAsync();
        var admin = await api.AdminAsync();
        await admin.PatchAsync($"/users/{name}/status", new { active = true });
        await admin.DeleteAsync("/users/khong-co");
        await Task.Delay(300);
        Assert.False(closed.IsCompleted);
    }

    [Fact]
    public async Task Creating_a_request_tells_the_floor()
    {
        await using var hub = api.Hub((await api.LoginAsync("Operator1")).AccessToken);
        await using var other = api.Hub((await api.LoginAsync("Operator2")).AccessToken);
        var events = new System.Collections.Concurrent.ConcurrentBag<string>();
        foreach (var type in new[] { "queue.changed", "event.logged" })
        {
            hub.On<object>(type, _ => events.Add(type));
            other.On<object>(type, _ => events.Add("F3 " + type));
        }
        await hub.StartAsync();
        await other.StartAsync();
        await hub.InvokeAsync("JoinFloor", "F2");
        await other.InvokeAsync("JoinFloor", "F3");
        await (await api.LoginAsync("Operator1")).PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = 1 });
        await Task.Delay(500);
        Assert.Equal(["event.logged", "queue.changed"], events.Order());
    }

    private static Task Closed(HubConnection hub)
    {
        var source = new TaskCompletionSource();
        hub.Closed += _ => { source.TrySetResult(); return Task.CompletedTask; };
        return source.Task;
    }
}
