using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

[Collection("api")]
public sealed class AuthTests(ApiFixture api)
{
    [Fact]
    public async Task Wrong_login_has_one_answer()
    {
        var name = await api.AddOperatorAsync();
        foreach (var body in new object[]
        {
            new { username = name, password = "sai-mat-khau-1" }, new { username = "khong-co", password = ApiFixture.Password },
            new { username = name, password = "" }, new { username = (string?)null, password = (string?)null }
        })
            (await api.Client().PostAsync("/auth/login", body)).IsProblem(401, "INVALID_CREDENTIALS", "Sai tên đăng nhập hoặc mật khẩu");
    }

    [Fact]
    public async Task Login_ignores_case_and_spaces_and_returns_the_user()
    {
        var name = await api.AddOperatorAsync();
        var reply = await api.Client().PostAsync("/auth/login", new { username = $"  {name.ToUpperInvariant()} ", password = ApiFixture.Password });
        Assert.Equal(200, reply.Status);
        var user = reply.Body!["user"]!;
        Assert.Equal(name, user["id"]!.ToString());
        Assert.Equal("F2", user["floor"]!.ToString());
        Assert.Equal("Tầng 2", user["floorName"]!.ToString());
        Assert.True((bool)user["isMe"]!);
        Assert.EndsWith(" hôm nay", user["lastLogin"]!.ToString());
        Assert.Null(reply.Body["firstLoginReason"]);
        Assert.False((bool)reply.Body["mustChangePassword"]!);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_username_for_a_while()
    {
        var name = await api.AddOperatorAsync();
        for (var i = 0; i < 5; i++)
            (await api.Client().PostAsync("/auth/login", new { username = name, password = "sai-" + i })).IsProblem(401, "INVALID_CREDENTIALS");
        // locked now: even the right password is refused, and the answer says to wait
        var locked = await api.Client().PostAsync("/auth/login", new { username = name, password = ApiFixture.Password });
        locked.IsProblem(429, "LOGIN_LOCKED");
        Assert.Contains("15 phút", locked.Text("detail"));
        // another user is not affected
        var other = await api.AddOperatorAsync();
        await api.LoginAsync(other);
    }

    [Fact]
    public async Task A_correct_login_clears_the_wrong_password_count()
    {
        var name = await api.AddOperatorAsync();
        for (var i = 0; i < 4; i++)
            (await api.Client().PostAsync("/auth/login", new { username = name, password = "sai" })).IsProblem(401, "INVALID_CREDENTIALS");
        await api.LoginAsync(name);
        for (var i = 0; i < 4; i++)
            (await api.Client().PostAsync("/auth/login", new { username = name, password = "sai" })).IsProblem(401, "INVALID_CREDENTIALS");
        await api.LoginAsync(name);
    }

    [Fact]
    public async Task Locked_account_cannot_login_but_wrong_password_stays_secret()
    {
        var name = await api.AddOperatorAsync(active: false);
        (await api.Client().PostAsync("/auth/login", new { username = name, password = ApiFixture.Password }))
            .IsProblem(403, "ACCOUNT_LOCKED", "Tài khoản đã bị khoá. Liên hệ Administrator.");
        (await api.Client().PostAsync("/auth/login", new { username = name, password = "sai-mat-khau-1" })).IsProblem(401, "INVALID_CREDENTIALS");
    }

    [Fact]
    public async Task Locking_stops_the_open_session_and_its_refresh_token()
    {
        var name = await api.AddOperatorAsync();
        var user = await api.LoginAsync(name);
        await (await api.AdminAsync()).PatchAsync($"/users/{name}/status", new { active = false });
        (await user.GetAsync("/auth/me")).IsProblem(403, "ACCOUNT_LOCKED");
        (await user.GetAsync("/floors")).IsProblem(403, "ACCOUNT_LOCKED");
        (await user.PostAsync("/auth/refresh", new { refreshToken = user.RefreshToken })).IsProblem(403, "ACCOUNT_LOCKED");
        // a stale token sent along must not block the public login endpoint
        (await user.PostAsync("/auth/login", new { username = name, password = "sai" })).IsProblem(401, "INVALID_CREDENTIALS");
    }

    [Fact]
    public async Task No_token_is_unauthenticated()
    {
        (await api.Client().GetAsync("/auth/me")).IsProblem(401, "UNAUTHENTICATED", "Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại.");
        (await api.Client().GetAsync("/users")).IsProblem(401, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task First_login_new_then_reset()
    {
        var admin = await api.AdminAsync();
        var name = api.NewName();
        var created = await admin.PostAsync("/users", new { username = name, fullName = "Người Mới", role = "OPERATOR", floor = "F3" });
        var temp = created.Text("tempPassword")!;

        var client = api.Client();
        var first = await client.PostAsync("/auth/login", new { username = name, password = temp });
        Assert.True((bool)first.Body!["mustChangePassword"]!);
        Assert.Equal("NEW", first.Text("firstLoginReason"));
        Assert.Equal("Chưa đăng nhập", first.Body["user"]!["lastLogin"]!.ToString());
        client.Use(first);
        (await client.GetAsync("/floors")).IsProblem(403, "PASSWORD_CHANGE_REQUIRED", "Cần đổi mật khẩu trước khi dùng hệ thống.");
        Assert.Equal(200, (await client.GetAsync("/auth/me")).Status);
        (await client.PostAsync("/auth/refresh", new { refreshToken = client.RefreshToken })).IsProblem(403, "PASSWORD_CHANGE_REQUIRED");

        var changed = await client.PostAsync("/auth/change-password", new { currentPassword = temp, newPassword = "Moi-12345" });
        Assert.Equal(200, changed.Status);
        Assert.False((bool)changed.Body!["mustChangePassword"]!);
        Assert.EndsWith(" hôm nay", changed.Body["user"]!["lastLogin"]!.ToString());
        client.Use(changed);
        Assert.Equal(200, (await client.GetAsync("/floors")).Status);

        var reset = await admin.PostAsync($"/users/{name}/reset-password");
        (await client.GetAsync("/floors")).IsProblem(403, "PASSWORD_CHANGE_REQUIRED");
        (await api.Client().PostAsync("/auth/login", new { username = name, password = "Moi-12345" })).IsProblem(401, "INVALID_CREDENTIALS");
        var again = await api.Client().PostAsync("/auth/login", new { username = name, password = reset.Text("tempPassword") });
        Assert.Equal("RESET", again.Text("firstLoginReason"));
    }

    [Theory]
    [InlineData("", "WEAK_PASSWORD", "Nhập mật khẩu mới")]
    [InlineData("abc1", "WEAK_PASSWORD", "Mật khẩu mới cần ít nhất 8 ký tự")]
    [InlineData("abcdefgh", "WEAK_PASSWORD", "Mật khẩu mới cần có cả chữ và số")]
    [InlineData("12345678", "WEAK_PASSWORD", "Mật khẩu mới cần có cả chữ và số")]
    [InlineData(ApiFixture.Password, "PASSWORD_SAME_AS_OLD", "Mật khẩu mới phải khác mật khẩu đang dùng")]
    public async Task Change_password_rules(string next, string code, string detail)
    {
        var user = await api.LoginAsync(await api.AddOperatorAsync());
        (await user.PostAsync("/auth/change-password", new { currentPassword = ApiFixture.Password, newPassword = next })).IsProblem(400, code, detail);
    }

    [Fact]
    public async Task Change_password_checks_current_and_username()
    {
        var name = await api.AddUserAsync("Ten.Dai." + Guid.NewGuid().ToString("N")[..8] + "1", "SUPERVISOR");
        var user = await api.LoginAsync(name);
        (await user.PostAsync("/auth/change-password", new { currentPassword = "sai", newPassword = "Moi-12345" }))
            .IsProblem(400, "WRONG_CURRENT_PASSWORD", "Mật khẩu hiện tại không đúng");
        (await user.PostAsync("/auth/change-password", new { currentPassword = ApiFixture.Password, newPassword = name.ToLowerInvariant() }))
            .IsProblem(400, "WEAK_PASSWORD", "Mật khẩu không được trùng tên đăng nhập");
    }

    [Fact]
    public async Task Change_password_revokes_other_sessions()
    {
        var name = await api.AddOperatorAsync();
        var other = await api.LoginAsync(name);
        var user = await api.LoginAsync(name);
        Assert.Equal(200, (await user.PostAsync("/auth/change-password", new { currentPassword = ApiFixture.Password, newPassword = "Moi-12345" })).Status);
        (await other.PostAsync("/auth/refresh", new { refreshToken = other.RefreshToken })).IsProblem(401, "AUTH_INVALID_REFRESH_TOKEN");
    }

    [Fact]
    public async Task Refresh_rotates_and_reuse_revokes_the_session()
    {
        var user = await api.LoginAsync(await api.AddOperatorAsync());
        var old = user.RefreshToken;
        var next = await user.PostAsync("/auth/refresh", new { refreshToken = old });
        Assert.Equal(200, next.Status);
        Assert.NotEqual(old, next.Text("refreshToken"));
        user.Use(next);
        Assert.Equal(200, (await user.GetAsync("/auth/me")).Status);

        (await user.PostAsync("/auth/refresh", new { refreshToken = old })).IsProblem(401, "AUTH_INVALID_REFRESH_TOKEN");
        (await user.PostAsync("/auth/refresh", new { refreshToken = user.RefreshToken })).IsProblem(401, "AUTH_INVALID_REFRESH_TOKEN");
    }

    [Fact]
    public async Task Parallel_refresh_with_one_token_has_one_winner()
    {
        var user = await api.LoginAsync(await api.AddOperatorAsync());
        var replies = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => api.Client().PostAsync("/auth/refresh", new { refreshToken = user.RefreshToken })));
        Assert.Equal(1, replies.Count(reply => reply.Status == 200));
    }

    [Fact]
    public async Task Refresh_works_after_the_access_token_expired_and_stops_after_seven_days()
    {
        var name = await api.AddOperatorAsync();
        try
        {
            // the token is issued in the past; bearer validation uses the real time
            api.Clock.Offset = TimeSpan.FromMinutes(-32);
            var user = await api.LoginAsync(name);
            api.Clock.Offset = TimeSpan.Zero;
            (await user.GetAsync("/auth/me")).IsProblem(401, "UNAUTHENTICATED");
            var next = await user.PostAsync("/auth/refresh", new { refreshToken = user.RefreshToken });
            Assert.Equal(200, next.Status);
            user.Use(next);
            Assert.Equal(200, (await user.GetAsync("/auth/me")).Status);

            api.Clock.Offset = TimeSpan.FromDays(7);
            (await user.PostAsync("/auth/refresh", new { refreshToken = user.RefreshToken })).IsProblem(401, "AUTH_INVALID_REFRESH_TOKEN");
        }
        finally { api.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Refresh_rejects_unknown_and_missing_token()
    {
        (await api.Client().PostAsync("/auth/refresh", new { refreshToken = "khong-co" })).IsProblem(401, "AUTH_INVALID_REFRESH_TOKEN");
        (await api.Client().PostAsync("/auth/refresh", new { })).IsProblem(400, "VALIDATION");
    }

    [Fact]
    public async Task Logout_without_body_revokes_the_session()
    {
        var user = await api.LoginAsync(await api.AddOperatorAsync());
        var reply = await user.PostAsync("/auth/logout");
        Assert.Equal(200, reply.Status);
        Assert.True((bool)reply.Body!["ok"]!);
        (await user.PostAsync("/auth/refresh", new { refreshToken = user.RefreshToken })).IsProblem(401, "AUTH_INVALID_REFRESH_TOKEN");
    }

    [Fact]
    public async Task Me_and_password_rules()
    {
        var me = await (await api.AdminAsync()).GetAsync("/auth/me");
        Assert.Equal("ADMIN", me.Text("role"));
        Assert.Equal("Admin12345", me.Body!["user"]!["id"]!.ToString());
        Assert.NotNull(me.Body["pendingResetRequests"]);
        var rules = await api.Client().GetAsync("/auth/password-rules");
        Assert.Equal(["Ít nhất 8 ký tự", "Có cả chữ và số", "Khác mật khẩu đang dùng và khác tên đăng nhập"],
            rules.Body!["rules"]!.AsArray().Select(rule => rule!.ToString()));
    }

    [Fact]
    public async Task Password_changed_and_login_are_logged_without_secrets()
    {
        var name = await api.AddOperatorAsync();
        var user = await api.LoginAsync(name);
        await user.PostAsync("/auth/change-password", new { currentPassword = ApiFixture.Password, newPassword = "Moi-12345" });
        var logs = await api.DbAsync(db => db.ActivityLogs.Where(log => log.User!.Username == name).ToListAsync());
        Assert.Contains(logs, log => log.Action == "AUTH_LOGIN");
        Assert.Contains(logs, log => log.Action == "PASSWORD_CHANGED");
        Assert.DoesNotContain(logs, log => log.TargetObject.Contains("12345"));
    }
}
