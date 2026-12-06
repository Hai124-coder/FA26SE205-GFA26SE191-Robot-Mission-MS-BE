using Microsoft.EntityFrameworkCore;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Phiên 7d, SC-18: charging history by robot code and station code, without GUID, on the floor of the Operator.</summary>
[Collection("api")]
public sealed class ChargingSessionApiTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Sessions_are_listed_by_public_codes_and_filtered_by_robot_code_and_floor()
    {
        var f3Robot = await api.DbAsync(db => db.Robots.Where(robot => robot.Zone.Code == "F3" && robot.RobotType.TypeCode == "MED_CART")
            .OrderBy(robot => robot.RobotCode).Select(robot => robot.RobotCode).FirstAsync());
        Assert.Equal(200, (await oper.PostAsync("/robots/MED-01/charge")).Status);
        Assert.Equal(200, (await oper.PostAsync("/robots/MED-02/charge")).Status);
        Assert.Equal(200, (await (await api.LoginAsync("Operator2")).PostAsync($"/robots/{f3Robot}/charge")).Status);

        var mine = await oper.GetAsync("/charging-sessions");
        Assert.Equal(200, mine.Status);
        Assert.Equal(2, mine.Body!["total"]!.GetValue<int>());
        var item = mine.Body["items"]!.AsArray().Single(value => value!["robot"]!.ToString() == "MED-01")!;
        Assert.Equal(("F2", "QUEUED", "Đang về trạm"), (item["floor"]!.ToString(), item["status"]!.ToString(), item["statusLabel"]!.ToString()));
        Assert.Matches(@"^\d{2}:\d{2}$", item["queuedAt"]!.ToString());
        Assert.False(string.IsNullOrEmpty(item["station"]!.ToString()));
        Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}-", mine.Body.ToJsonString());

        var one = await oper.GetAsync("/charging-sessions?robotId=MED-02");
        Assert.Equal(["MED-02"], one.Body!["items"]!.AsArray().Select(value => value!["robot"]!.ToString()));
        Assert.Equal(0, (await oper.GetAsync($"/charging-sessions?robotId={f3Robot}")).Body!["total"]!.GetValue<int>());
        Assert.Equal(3, (await (await api.LoginAsync("Supervisor1")).GetAsync("/charging-sessions")).Body!["total"]!.GetValue<int>());
        (await oper.GetAsync("/charging-sessions?pageSize=500")).IsProblem(400, "VALIDATION");
        (await oper.GetAsync("/charging-sessions?from=2026-12-06&to=2026-12-01")).IsProblem(400, "CHARGING_SESSIONS_INVALID_QUERY", "Điều kiện lọc phiên sạc không hợp lệ");
    }
}
