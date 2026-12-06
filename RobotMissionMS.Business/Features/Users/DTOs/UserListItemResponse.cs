namespace RobotMissionMS.Business.Features.Users.DTOs;

public sealed class UserListItemResponse
{
    public required Guid Id { get; init; }

    public required string Username { get; init; }

    public required string FullName { get; init; }

    public string? Email { get; init; }

    public required string Role { get; init; }

    public string? Floor { get; init; }

    public string? FloorName { get; init; }

    public required bool IsActive { get; init; }

    public required bool MustChangePassword { get; init; }

    public required bool HasOpenResetRequest { get; init; }

    public required bool IsFixed { get; init; }

    /// <summary>The fixed Administrator or the last active one: cannot be locked, deleted or given another role.</summary>
    public required bool IsLastAdmin { get; init; }

    public DateTime? LastLoginAt { get; init; }

    public required DateTime CreatedAt { get; init; }
}

public sealed record UserRoleCount(string Role, int Total, int Active);

public sealed record UserListResponse(IReadOnlyList<UserListItemResponse> Items, IReadOnlyList<UserRoleCount> Counts, int Total);

public sealed record UserChange(UserListItemResponse User, bool Changed);

/// <summary>The temporary password is returned once and stored only as a hash.</summary>
public sealed record UserWithPassword(UserListItemResponse User, string TempPassword);
