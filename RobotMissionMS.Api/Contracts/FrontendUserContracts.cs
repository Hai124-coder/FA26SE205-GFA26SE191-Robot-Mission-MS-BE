using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Users.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Api.Contracts;

/// <summary>userDto of the frontend. Id is the username; the GUID stays inside the backend.</summary>
public sealed record FrontendUser(string Id, string Username, string FullName, string Role, string? Floor, string? FloorName,
    bool Active, bool MustChangePassword, bool HasOpenResetRequest, string LastLogin, bool Fixed, bool IsMe, string ProtectedReason);
public sealed record FrontendUserCount(string Role, int Active, int Total, int Locked);
public sealed record FrontendPermission(string Role, IReadOnlyList<string> Items);
public sealed record FrontendUsersResponse(IReadOnlyList<FrontendUser> Items, IReadOnlyList<FrontendUserCount> Counts,
    int Total, IReadOnlyList<FrontendPermission> Permissions);
public sealed record FrontendUserResponse(FrontendUser User);
public sealed record FrontendUserMutation(FrontendUser User, bool Changed);
public sealed record FrontendUserPassword(FrontendUser User, string TempPassword);
public sealed record FrontendResetRequest(string Id, string UserId, string FullName, string Role, string? FloorName, string Note,
    string RequestedAt, string Status);

public static class FrontendUserContractMapper
{
    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);
    private static readonly string[] Roles = ["OPERATOR", "SUPERVISOR", "ADMIN"];

    private static readonly IReadOnlyList<FrontendPermission> Permissions =
    [
        new("OPERATOR", ["Chỉ thấy và điều phối tầng được gán", "Tạo nhiệm vụ (đơn lẻ, import Excel), theo dõi điều phối và can thiệp khi cần",
            "Theo dõi bản đồ và chuyến, xử lý cảnh báo & sự cố, lịch định kỳ"]),
        new("SUPERVISOR", ["Xem tổng quan, báo cáo vận hành, lịch sử điều phối và nhiệm vụ, hiệu suất robot",
            "Xem bản đồ, chuyến, hàng chờ, cảnh báo, lịch, nhật ký (chỉ xem)"]),
        new("ADMIN", ["Quản lý người dùng, tầng, bản đồ, điểm dừng, robot và loại robot", "Cấu hình danh mục hàng, loại nhiệm vụ và luật"])
    ];

    public static FrontendUsersResponse ToFrontend(this UserListResponse list, Guid currentUserId, DateTimeOffset now) => new(
        list.Items.Select(user => user.ToFrontend(currentUserId, now)).ToList(),
        Roles.Select(role => list.Counts.SingleOrDefault(count => count.Role == role) is { } count
            ? new FrontendUserCount(role, count.Active, count.Total, count.Total - count.Active)
            : new FrontendUserCount(role, 0, 0, 0)).ToList(),
        list.Total, Permissions);

    public static FrontendUser ToFrontend(this UserListItemResponse user, Guid currentUserId, DateTimeOffset now)
    {
        var isMe = user.Id == currentUserId;
        var isOperator = user.Role == "OPERATOR";
        var reason = isMe ? "Không thể thao tác trên tài khoản đang đăng nhập"
            : !user.IsLastAdmin ? string.Empty
            : user.IsFixed ? "Đây là tài khoản Administrator cố định của hệ thống" : "Đây là Administrator hoạt động cuối cùng";
        return new FrontendUser(user.Username, user.Username, user.FullName, user.Role, isOperator ? user.Floor : null,
            isOperator ? ShortFloorName(user.FloorName) : null, user.IsActive, user.MustChangePassword, user.HasOpenResetRequest,
            LastLogin(user.LastLoginAt, now), user.IsFixed, isMe, reason);
    }

    /// <summary>Expects User, User.Role and User.Zone to be loaded.</summary>
    public static FrontendResetRequest ToFrontend(this PasswordResetRequest request, DateTime now) => new(
        request.RequestCode, request.User.Username, request.User.FullName, request.User.Role.Name,
        request.User.Role.Name == "OPERATOR" ? ShortFloorName(request.User.Zone?.Name) : null,
        request.Note ?? string.Empty, VietnamTime.When(request.RequestedAt, now), request.Status switch
        {
            PasswordResetRequestStatus.Open => "OPEN",
            PasswordResetRequestStatus.Done => "DONE",
            PasswordResetRequestStatus.Rejected => "REJECTED",
            PasswordResetRequestStatus.Cancelled => "CANCELLED",
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        });

    /// <summary>"07:25 hôm nay", "Hôm qua 17:42", "10/10 15:05" (Vietnam time).</summary>
    public static string LastLogin(DateTime? utc, DateTimeOffset now)
    {
        if (utc is null) return "Chưa đăng nhập";
        var at = Local(utc.Value);
        return (now.ToOffset(Vietnam).Date - at.Date).Days switch
        {
            0 => at.ToString("HH':'mm") + " hôm nay",
            1 => "Hôm qua " + at.ToString("HH':'mm"),
            _ => at.ToString("dd'/'MM HH':'mm")
        };
    }

    public static string? ShortFloorName(string? name) => name?.Split(" — ")[0];

    private static DateTimeOffset Local(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToOffset(Vietnam);
}
