using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Auth.DTOs;
using RobotMissionMS.Business.Features.Auth.Services;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Requests are created through the service because the endpoint is limited per IP (tested once below).</summary>
[Collection("api")]
public sealed class PasswordResetTests(ApiFixture api)
{
    private Task<ForgotPasswordResult> ForgotAsync(string username, string? note = null) =>
        api.ServiceAsync<IAuthService, ForgotPasswordResult>(service => service.ForgotPasswordAsync(new ForgotPasswordRequest { Username = username, Note = note }));

    private async Task<JsonNode?> OpenRequestAsync(ApiClient admin, string username) =>
        (await admin.GetAsync("/password-reset-requests")).Body!["items"]!.AsArray().SingleOrDefault(item => item!["userId"]!.ToString() == username);

    private Task<PasswordResetRequestStatus> StatusAsync(string code) =>
        api.DbAsync(db => db.PasswordResetRequests.Where(value => value.RequestCode == code).Select(value => value.Status).SingleAsync());

    [Fact]
    public async Task Request_is_listed_for_the_administrator_once()
    {
        var admin = await api.AdminAsync();
        var name = await api.AddOperatorAsync();
        var first = await ForgotAsync($" {name.ToUpperInvariant()} ", "  " + new string('a', 200));
        Assert.Matches("^YM-[0-9]{3,}$", first.CreatedCode);
        Assert.Null((await ForgotAsync(name)).CreatedCode);

        var item = (await OpenRequestAsync(admin, name))!;
        Assert.Equal(first.CreatedCode, item["id"]!.ToString());
        Assert.Equal(120, item["note"]!.ToString().Length);
        Assert.Equal("Tầng 2", item["floorName"]!.ToString());
        Assert.Equal("OPERATOR", item["role"]!.ToString());
        Assert.Equal("OPEN", item["status"]!.ToString());
        Assert.Matches("^[0-9]{2}:[0-9]{2}$", item["requestedAt"]!.ToString());
        Assert.True((bool)(await admin.GetAsync("/users")).Body!["items"]!.AsArray().Single(user => user!["id"]!.ToString() == name)!["hasOpenResetRequest"]!);
        Assert.True((int)(await admin.GetAsync("/auth/me")).Body!["pendingResetRequests"]! >= 1);
    }

    [Fact]
    public async Task Parallel_requests_create_one()
    {
        var name = await api.AddOperatorAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ForgotAsync(name)));
        Assert.Equal(1, results.Count(result => result.CreatedCode is not null));
    }

    [Fact]
    public async Task Unknown_locked_deleted_and_fixed_accounts_create_nothing()
    {
        var deleted = await api.AddOperatorAsync();
        await (await api.AdminAsync()).DeleteAsync($"/users/{deleted}");
        foreach (var name in new[] { "khong-co", "", "Admin12345", deleted, await api.AddOperatorAsync(active: false) })
            Assert.Null((await ForgotAsync(name)).CreatedCode);
    }

    [Fact]
    public async Task Reject_keeps_the_password_and_works_once()
    {
        var admin = await api.AdminAsync();
        var name = await api.AddOperatorAsync();
        var code = (await ForgotAsync(name)).CreatedCode!;
        var reply = await admin.PostAsync($"/password-reset-requests/{code}/reject");
        Assert.Equal(200, reply.Status);
        Assert.True((bool)reply.Body!["ok"]!);
        Assert.Equal(PasswordResetRequestStatus.Rejected, await StatusAsync(code));
        (await admin.PostAsync($"/password-reset-requests/{code}/reject")).IsProblem(404, "NOT_FOUND", "Yêu cầu không còn mở");
        (await admin.PostAsync("/password-reset-requests/YM-000/reject")).IsProblem(404, "NOT_FOUND");
        await api.LoginAsync(name);
        Assert.NotNull((await ForgotAsync(name)).CreatedCode);
    }

    [Fact]
    public async Task Reset_closes_the_request_as_done()
    {
        var admin = await api.AdminAsync();
        var name = await api.AddOperatorAsync();
        var code = (await ForgotAsync(name)).CreatedCode!;
        var reset = await admin.PostAsync($"/users/{name}/reset-password");
        Assert.Equal(200, reset.Status);
        Assert.False((bool)reset.Body!["user"]!["hasOpenResetRequest"]!);
        Assert.True((bool)reset.Body["user"]!["mustChangePassword"]!);
        Assert.Equal(PasswordResetRequestStatus.Done, await StatusAsync(code));
        Assert.Null(await OpenRequestAsync(admin, name));
        Assert.Contains((await admin.GetAsync("/password-reset-requests?status=DONE")).Body!["items"]!.AsArray(), item => item!["id"]!.ToString() == code);
        (await admin.GetAsync("/password-reset-requests?status=GI_DO")).IsProblem(400, "VALIDATION");
    }

    [Fact]
    public async Task Login_with_the_old_password_cancels_the_request()
    {
        var name = await api.AddOperatorAsync();
        var code = (await ForgotAsync(name)).CreatedCode!;
        (await api.Client().PostAsync("/auth/login", new { username = name, password = "sai-mat-khau-1" })).IsProblem(401, "INVALID_CREDENTIALS");
        Assert.Equal(PasswordResetRequestStatus.Open, await StatusAsync(code));
        await api.LoginAsync(name);
        Assert.Equal(PasswordResetRequestStatus.Cancelled, await StatusAsync(code));
    }

    [Fact]
    public async Task Login_with_a_temporary_password_keeps_the_request()
    {
        var admin = await api.AdminAsync();
        var name = api.NewName();
        var temp = (await admin.PostAsync("/users", new { username = name, fullName = "Người Mới", role = "SUPERVISOR" })).Text("tempPassword")!;
        var code = (await ForgotAsync(name)).CreatedCode!;
        await api.LoginAsync(name, temp);
        Assert.Equal(PasswordResetRequestStatus.Open, await StatusAsync(code));
    }

    [Fact]
    public async Task Endpoint_gives_one_answer_then_limits_by_ip()
    {
        var name = await api.AddOperatorAsync();
        var replies = new List<ApiReply>();
        foreach (var username in new[] { name, "khong-co", "Admin12345", "", name, name })
            replies.Add(await api.Client().PostAsync("/auth/forgot-password", new { username, note = "ca sáng" }));
        Assert.All(replies.Take(5), reply =>
        {
            Assert.Equal(202, reply.Status);
            Assert.Equal("""{"accepted":true}""", reply.Body!.ToJsonString());
        });
        replies[5].IsProblem(429, "TOO_MANY_REQUESTS");
    }
}
