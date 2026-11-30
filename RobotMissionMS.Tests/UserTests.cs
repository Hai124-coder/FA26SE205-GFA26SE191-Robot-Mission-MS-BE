using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using Xunit;

namespace RobotMissionMS.Tests;

[Collection("api")]
public sealed class UserTests(ApiFixture api)
{
    private const string OneAdmin = "Hệ thống chỉ có một tài khoản Administrator cố định";

    private static object Body(string username, string role = "OPERATOR", string? floor = "F2", string fullName = "Võ Minh Tâm") =>
        new { username, fullName, role, floor };

    [Fact]
    public async Task Only_an_administrator_may_manage_users()
    {
        var target = await api.AddOperatorAsync();
        var oper = await api.LoginAsync(await api.AddOperatorAsync());
        var sup = await api.LoginAsync(await api.AddUserAsync(api.NewName(), "SUPERVISOR"));
        foreach (var (client, role) in new[] { (oper, "OPERATOR"), (sup, "SUPERVISOR") })
        {
            var detail = $"{role} không có quyền thực hiện thao tác này (BR-30).";
            (await client.GetAsync("/users")).IsProblem(403, "FORBIDDEN", detail);
            (await client.PostAsync("/users", Body("ai.do"))).IsProblem(403, "FORBIDDEN", detail);
            (await client.PutAsync($"/users/{target}", Body(target))).IsProblem(403, "FORBIDDEN", detail);
            (await client.PatchAsync($"/users/{target}/status", new { active = false })).IsProblem(403, "FORBIDDEN", detail);
            (await client.DeleteAsync($"/users/{target}")).IsProblem(403, "FORBIDDEN", detail);
            (await client.PostAsync($"/users/{target}/reset-password")).IsProblem(403, "FORBIDDEN", detail);
            (await client.GetAsync("/password-reset-requests")).IsProblem(403, "FORBIDDEN", detail);
            (await client.PostAsync("/password-reset-requests/YM-100/reject")).IsProblem(403, "FORBIDDEN", detail);
        }
    }

    [Fact]
    public async Task List_has_the_mock_shape_and_is_not_paged()
    {
        for (var i = 0; i < 21; i++) await api.AddOperatorAsync();
        var list = await (await api.AdminAsync()).GetAsync("/users");
        var items = list.Body!["items"]!.AsArray();
        Assert.Equal((int)list.Body["total"]!, items.Count);
        Assert.True(items.Count > 20);
        Assert.Equal(["OPERATOR", "SUPERVISOR", "ADMIN"], list.Body["counts"]!.AsArray().Select(count => count!["role"]!.ToString()));
        Assert.Equal(["OPERATOR", "SUPERVISOR", "ADMIN"], list.Body["permissions"]!.AsArray().Select(value => value!["role"]!.ToString()));
        var admin = items.Single(item => item!["id"]!.ToString() == "Admin12345")!;
        Assert.True((bool)admin["fixed"]!);
        Assert.True((bool)admin["isMe"]!);
        Assert.Equal("Không thể thao tác trên tài khoản đang đăng nhập", admin["protectedReason"]!.ToString());
        Assert.Null(admin["floor"]);
        Assert.Equal("", items.First(item => item!["role"]!.ToString() == "OPERATOR")!["protectedReason"]!.ToString());
        Assert.Equal(["active", "fixed", "floor", "floorName", "fullName", "hasOpenResetRequest", "id", "isMe", "lastLogin", "mustChangePassword", "protectedReason", "role", "username"],
            admin.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
        var supervisors = await (await api.AdminAsync()).GetAsync("/users?role=SUPERVISOR");
        Assert.All(supervisors.Body!["items"]!.AsArray(), item => Assert.Equal("SUPERVISOR", item!["role"]!.ToString()));
        Assert.Equal(items.Count, (int)supervisors.Body["total"]!);
    }

    [Fact]
    public async Task Create_returns_a_temporary_password_once()
    {
        var admin = await api.AdminAsync();
        var name = api.NewName();
        var reply = await admin.PostAsync("/users", Body($" {name} ", floor: "F3"));
        Assert.Equal(201, reply.Status);
        Assert.Equal(name, reply.Body!["user"]!["id"]!.ToString());
        Assert.Equal("Tầng 3", reply.Body["user"]!["floorName"]!.ToString());
        Assert.True((bool)reply.Body["user"]!["mustChangePassword"]!);
        Assert.Equal("Chưa đăng nhập", reply.Body["user"]!["lastLogin"]!.ToString());
        var temp = reply.Text("tempPassword")!;
        Assert.Equal(10, temp.Length);
        Assert.Contains(temp, char.IsLetter);
        Assert.Contains(temp, char.IsDigit);
        Assert.DoesNotContain(temp, (await admin.GetAsync("/users")).Body!.ToJsonString());
    }

    [Fact]
    public async Task Create_rules()
    {
        var admin = await api.AdminAsync();
        var name = await api.AddOperatorAsync();
        (await admin.PostAsync("/users", Body("ten.moi", fullName: "  "))).IsProblem(400, "VALIDATION", "Nhập họ tên");
        (await admin.PostAsync("/users", Body("ten.moi", role: "ADMIN"))).IsProblem(400, "ADMIN_FIXED", OneAdmin);
        (await admin.PostAsync("/users", Body("ten.moi", role: "GI_DO"))).IsProblem(400, "ADMIN_FIXED", OneAdmin);
        foreach (var bad in new[] { "ab", "có dấu", "a b c", new string('a', 33), "" })
            (await admin.PostAsync("/users", Body(bad))).IsProblem(400, "VALIDATION", "Tên đăng nhập gồm 3 đến 32 ký tự: chữ, số, dấu chấm, gạch dưới hoặc gạch ngang");
        (await admin.PostAsync("/users", Body(name.ToUpperInvariant()))).IsProblem(409, "USERNAME_TAKEN", "Tên đăng nhập đã tồn tại");
        foreach (var floor in new[] { null, "", "F9" })
            (await admin.PostAsync("/users", Body("ten.moi", floor: floor))).IsProblem(400, "VALIDATION", "Chọn tầng phụ trách cho Operator");
        var supervisor = await admin.PostAsync("/users", Body(api.NewName(), role: "SUPERVISOR", floor: "F2"));
        Assert.Equal(201, supervisor.Status);
        Assert.Null(supervisor.Body!["user"]!["floor"]);
    }

    [Fact]
    public async Task Parallel_create_with_one_name_has_one_winner()
    {
        var admin = await api.AdminAsync();
        var name = api.NewName();
        var replies = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => admin.PostAsync("/users", Body(i % 2 == 0 ? name : name.ToUpperInvariant()))));
        Assert.Equal(1, replies.Count(reply => reply.Status == 201));
        Assert.All(replies.Where(reply => reply.Status != 201), reply => reply.IsProblem(409, "USERNAME_TAKEN"));
    }

    [Fact]
    public async Task Update_reports_whether_anything_changed()
    {
        var admin = await api.AdminAsync();
        var name = await api.AddOperatorAsync();
        var same = await admin.PutAsync($"/users/{name}", Body(name, fullName: "Tên " + name));
        Assert.False((bool)same.Body!["changed"]!);
        Assert.Equal(0, await api.DbAsync(db => db.ActivityLogs.CountAsync(log => log.Action == "USER_UPDATED"
            && db.Users.Any(user => user.Username == name && log.TargetObject == "User:" + user.Id.ToString()))));
        var moved = await admin.PutAsync($"/users/{name.ToUpperInvariant()}", Body(name, floor: "F3", fullName: "Tên mới"));
        Assert.True((bool)moved.Body!["changed"]!);
        Assert.Equal("Tầng 3", moved.Body["user"]!["floorName"]!.ToString());
        var supervisor = await admin.PutAsync($"/users/{name}", Body(name, role: "SUPERVISOR", floor: "F3"));
        Assert.Null(supervisor.Body!["user"]!["floor"]);
        (await admin.PutAsync($"/users/{name}", Body(name, floor: null))).IsProblem(400, "VALIDATION", "Chọn tầng phụ trách cho Operator");
        (await admin.PutAsync($"/users/{name}", Body(name, role: "GI_DO"))).IsProblem(400, "VALIDATION", "Vai trò không hợp lệ");
        (await admin.PutAsync($"/users/{name}", Body(name, fullName: ""))).IsProblem(400, "VALIDATION", "Nhập họ tên");
        (await admin.PutAsync("/users/khong-co", Body("x"))).IsProblem(404, "NOT_FOUND", "Tài khoản không còn tồn tại");
    }

    [Fact]
    public async Task Nobody_becomes_administrator()
    {
        var name = await api.AddOperatorAsync();
        (await (await api.AdminAsync()).PutAsync($"/users/{name}", Body(name, role: "ADMIN"))).IsProblem(400, "ADMIN_FIXED", OneAdmin);
    }

    [Fact]
    public async Task Nobody_acts_on_their_own_account()
    {
        var admin = await api.AdminAsync();
        (await admin.PutAsync("/users/Admin12345", Body("Admin12345"))).IsProblem(400, "SELF_ROLE", "Không tự đổi vai trò của tài khoản đang đăng nhập");
        (await admin.PatchAsync("/users/admin12345/status", new { active = false })).IsProblem(400, "SELF_LOCK", "Không thể khoá tài khoản đang đăng nhập");
        (await admin.DeleteAsync("/users/Admin12345")).IsProblem(400, "ADMIN_FIXED", "Không thể xoá tài khoản này");
        (await admin.PostAsync("/users/Admin12345/reset-password")).IsProblem(400, "USE_CHANGE_PASSWORD", "Dùng “Đổi mật khẩu” cho tài khoản của bạn");
        Assert.True((bool)(await admin.PutAsync("/users/Admin12345", Body("x", role: "ADMIN", fullName: "Nguyễn Quốc Bảo"))).Body!["changed"]!);
    }

    [Fact]
    public async Task Another_administrator_cannot_touch_the_fixed_one()
    {
        var second = await api.AddUserAsync(api.NewName(), "ADMIN");
        var other = await api.LoginAsync(second);
        (await other.PutAsync("/users/Admin12345", Body("x"))).IsProblem(400, "ADMIN_FIXED", "Không đổi vai trò của tài khoản Administrator cố định");
        (await other.PatchAsync("/users/Admin12345/status", new { active = false })).IsProblem(400, "ADMIN_FIXED", "Không khoá được tài khoản Administrator cố định");
        (await other.DeleteAsync("/users/Admin12345")).IsProblem(400, "ADMIN_FIXED", "Không thể xoá tài khoản này");
        var list = await other.GetAsync("/users");
        Assert.Equal("Đây là tài khoản Administrator cố định của hệ thống",
            list.Body!["items"]!.AsArray().Single(item => item!["id"]!.ToString() == "Admin12345")!["protectedReason"]!.ToString());
        Assert.Equal(200, (await (await api.AdminAsync()).DeleteAsync($"/users/{second}")).Status);
    }

    [Fact]
    public async Task Two_administrators_cannot_remove_each_other_at_once()
    {
        // Without the fixed account, the last-administrator rule alone must hold.
        await api.DbAsync(db => db.Users.Where(user => user.Username == "Admin12345").ExecuteUpdateAsync(set => set.SetProperty(user => user.IsFixed, false)));
        var left = await api.AddUserAsync(api.NewName(), "ADMIN");
        var right = await api.AddUserAsync(api.NewName(), "ADMIN");
        try
        {
            var leftClient = await api.LoginAsync(left);
            var rightClient = await api.LoginAsync(right);
            Assert.Equal(200, (await leftClient.PatchAsync("/users/Admin12345/status", new { active = false })).Status);
            await Task.WhenAll(leftClient.DeleteAsync($"/users/{right}"), rightClient.DeleteAsync($"/users/{left}"));
            Assert.Equal(1, await api.DbAsync(db => db.Users.CountAsync(user => user.Role.Name == "ADMIN" && user.IsActive && user.DeletedAt == null)));
        }
        finally
        {
            await api.DbAsync(db => db.Users.Where(user => user.Username == "Admin12345")
                .ExecuteUpdateAsync(set => set.SetProperty(user => user.IsFixed, true).SetProperty(user => user.IsActive, true)));
            foreach (var name in new[] { left, right })
                await api.DbAsync(db => db.Users.Where(user => user.Username == name && user.DeletedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(user => user.DeletedAt, DateTime.UtcNow).SetProperty(user => user.IsActive, false)));
        }
    }

    [Fact]
    public async Task Lock_and_unlock()
    {
        var admin = await api.AdminAsync();
        var name = await api.AddOperatorAsync();
        Assert.False((bool)(await admin.PatchAsync($"/users/{name}/status", new { active = false })).Body!["user"]!["active"]!);
        (await api.Client().PostAsync("/auth/login", new { username = name, password = ApiFixture.Password })).IsProblem(403, "ACCOUNT_LOCKED");
        Assert.True((bool)(await admin.PatchAsync($"/users/{name}/status", new { active = true })).Body!["user"]!["active"]!);
        await api.LoginAsync(name);
        (await admin.PatchAsync($"/users/{name}/status", new { })).IsProblem(400, "VALIDATION");
        (await admin.PatchAsync("/users/khong-co/status", new { active = true })).IsProblem(404, "NOT_FOUND");
    }

    [Fact]
    public async Task Soft_delete_hides_the_account_keeps_the_row_and_frees_the_name()
    {
        var admin = await api.AdminAsync();
        var name = await api.AddOperatorAsync();
        var user = await api.LoginAsync(name);
        await api.DbAsync(async db =>
        {
            db.PasswordResetRequests.Add(new() { Id = Guid.NewGuid(), UserId = (await db.Users.SingleAsync(value => value.Username == name)).Id, RequestedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        });
        Assert.True((bool)(await admin.DeleteAsync($"/users/{name}")).Body!["ok"]!);

        Assert.DoesNotContain((await admin.GetAsync("/users")).Body!["items"]!.AsArray(), item => item!["id"]!.ToString() == name);
        Assert.DoesNotContain((await admin.GetAsync("/password-reset-requests")).Body!["items"]!.AsArray(), item => item!["userId"]!.ToString() == name);
        (await user.GetAsync("/auth/me")).IsProblem(401, "UNAUTHENTICATED");
        (await user.PostAsync("/auth/refresh", new { refreshToken = user.RefreshToken })).IsProblem(401, "AUTH_INVALID_REFRESH_TOKEN");
        (await api.Client().PostAsync("/auth/login", new { username = name, password = ApiFixture.Password })).IsProblem(401, "INVALID_CREDENTIALS");
        (await admin.DeleteAsync($"/users/{name}")).IsProblem(404, "NOT_FOUND");
        (await admin.PostAsync($"/users/{name}/reset-password")).IsProblem(404, "NOT_FOUND");
        Assert.NotNull(await api.DbAsync(db => db.Users.Where(value => value.Username == name).Select(value => value.DeletedAt).SingleAsync()));

        var again = await admin.PostAsync("/users", Body(name));
        Assert.Equal(201, again.Status);
        await api.LoginAsync(name, again.Text("tempPassword")!);
        Assert.Equal(2, await api.DbAsync(db => db.Users.CountAsync(value => value.Username == name)));
    }

    [Theory]
    [InlineData("2026-11-30T00:25:00Z", "07:25 hôm nay")]
    [InlineData("2026-11-29T17:00:00Z", "00:00 hôm nay")]
    [InlineData("2026-11-29T16:59:00Z", "Hôm qua 23:59")]
    [InlineData("2026-10-10T08:05:00Z", "10/10 15:05")]
    public void Last_login_uses_vietnam_time(string at, string expected) =>
        Assert.Equal(expected, FrontendUserContractMapper.LastLogin(DateTimeOffset.Parse(at).UtcDateTime, DateTimeOffset.Parse("2026-11-30T09:00:00Z")));
}
