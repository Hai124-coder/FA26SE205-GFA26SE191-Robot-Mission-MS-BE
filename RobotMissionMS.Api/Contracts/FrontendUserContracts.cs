using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Users.DTOs;

namespace RobotMissionMS.Api.Contracts;

public sealed record FrontendUser(string Id, string Username, string FullName, string Role, string? Floor, string? FloorName,
    bool Active, bool MustChangePassword, bool HasOpenResetRequest, string? LastLogin, bool IsMe, bool Fixed, string? ProtectedReason);
public sealed record FrontendUserCount(string Role, int Total, int Active, int Locked);
public sealed record FrontendPermission(string Role, IReadOnlyList<string> Items);
public sealed record FrontendUsersResponse(IReadOnlyList<FrontendUser> Items, IReadOnlyList<FrontendUserCount> Counts,
    IReadOnlyList<FrontendPermission> Permissions, int Total);

public static class FrontendUserContractMapper
{
    public static FrontendUsersResponse ToFrontendUsers(this PagedResponse<UserListItemResponse> page,
        IReadOnlyList<FrontendUserCount> counts, Guid? currentUserId) => new(
        page.Items.Select(user => new FrontendUser(user.Id.ToString("D"), user.Username, user.FullName, user.Role,
            user.Floor, user.Floor, user.IsActive, user.MustChangePassword, user.HasOpenResetRequest,
            Clock(user.LastLoginAt), currentUserId == user.Id, false, null)).ToList(),
        counts, Permissions, page.Total);

    private static readonly IReadOnlyList<FrontendPermission> Permissions =
    [
        new("ADMIN", ["Quản lý tài khoản, danh mục và cấu hình", "Xem toàn bộ tầng"]),
        new("OPERATOR", ["Tạo và điều phối nhiệm vụ tại tầng được gán", "Xử lý sự cố vận hành"]),
        new("SUPERVISOR", ["Chỉ xem hoạt động và báo cáo"])
    ];

    private static string? Clock(DateTimeOffset? value) => value?.ToLocalTime().ToString("HH:mm");
}
