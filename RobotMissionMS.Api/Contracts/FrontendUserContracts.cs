using RobotMissionMS.Business.Features.Users.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>User row shape expected by the current UsersPage React component.</summary>
public sealed class FrontendUserListItemResponse
{
    public required Guid Id { get; init; }
    public required string Username { get; init; }
    public required string FullName { get; init; }
    public required string Role { get; init; }
    public string? Floor { get; init; }
    public string? FloorName { get; init; }
    public required bool Active { get; init; }
    public required bool MustChangePassword { get; init; }
    public required bool HasOpenResetRequest { get; init; }
    public DateTimeOffset? LastLogin { get; init; }
    public required bool IsMe { get; init; }
    public required bool Fixed { get; init; }
    public string? ProtectedReason { get; init; }
}

public sealed class FrontendRoleCountResponse
{
    public required string Role { get; init; }
    public required int Active { get; init; }
    public required int Total { get; init; }
    public required int Locked { get; init; }
}

public sealed class FrontendRolePermissionsResponse
{
    public required string Role { get; init; }
    public required IReadOnlyList<string> Items { get; init; }
}

public sealed class FrontendUsersPageResponse
{
    public required IReadOnlyList<FrontendUserListItemResponse> Items { get; init; }
    public required IReadOnlyList<FrontendRoleCountResponse> Counts { get; init; }
    public required IReadOnlyList<FrontendRolePermissionsResponse> Permissions { get; init; }
    public required int Page { get; init; }
    public required int PageSize { get; init; }
    public required int Total { get; init; }
}

public sealed class FrontendUserCommandResponse
{
    public required FrontendUserListItemResponse User { get; init; }
    public bool Changed { get; init; }
    public string? TempPassword { get; init; }
}

public sealed class FrontendPasswordResetRequestItemResponse
{
    public required Guid Id { get; init; }
    public required Guid UserId { get; init; }
    public required string Username { get; init; }
    public required string FullName { get; init; }
    public required string Role { get; init; }
    public string? Floor { get; init; }
    public string? FloorName { get; init; }
    public string? Note { get; init; }
    public required string Status { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset? ProcessedAt { get; init; }
    public Guid? ProcessedByUserId { get; init; }
}

public sealed class FrontendPasswordResetRequestsResponse
{
    public required IReadOnlyList<FrontendPasswordResetRequestItemResponse> Items { get; init; }
}

public static class FrontendUserContractMapper
{
    public static FrontendUserListItemResponse ToFrontendUser(
        this UserListItemResponse user,
        string? floorName = null,
        bool isMe = false,
        bool fixedAccount = false,
        string? protectedReason = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new FrontendUserListItemResponse
        {
            Id = user.Id,
            Username = user.Username,
            FullName = user.FullName,
            Role = user.Role,
            Floor = user.Floor,
            FloorName = floorName,
            Active = user.IsActive,
            MustChangePassword = user.MustChangePassword,
            HasOpenResetRequest = user.HasOpenResetRequest,
            LastLogin = user.LastLoginAt,
            IsMe = isMe,
            Fixed = fixedAccount,
            ProtectedReason = protectedReason
        };
    }
}
