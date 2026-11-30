namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

/// <summary>
/// Data access for user administration. Deleted accounts are never returned. Rows contain no
/// password hash or refresh-token data. Every write adds its audit line in the same transaction.
/// </summary>
public interface IUserRepository
{
    /// <summary>Every account, oldest first.</summary>
    Task<IReadOnlyList<UserListRow>> GetUsersAsync(CancellationToken cancellationToken = default);
    Task<UserListRow?> FindUserByIdAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<UserListRow?> FindUserByUsernameAsync(string username, CancellationToken cancellationToken = default);
    Task<bool> UsernameExistsAsync(string username, CancellationToken cancellationToken = default);
    Task<int> CountActiveAdminsAsync(CancellationToken cancellationToken = default);
    Task<RoleRecord?> FindRoleByNameAsync(string roleName, CancellationToken cancellationToken = default);
    Task<ZoneRecord?> FindZoneByCodeAsync(string zoneCode, CancellationToken cancellationToken = default);

    Task<UserWriteError?> CreateUserAsync(UserCreateRecord user, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default);

    Task<UserWriteError?> UpdateUserAsync(Guid userId, string fullName, Guid roleId, Guid? zoneId, Guid actorId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Locking an account also revokes its refresh tokens.</summary>
    Task<UserWriteError?> UpdateUserStatusAsync(Guid userId, bool isActive, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default);

    /// <summary>Stores the hash, revokes refresh tokens and closes the open reset request as DONE.</summary>
    Task<UserWriteError?> ResetUserPasswordAsync(Guid userId, string passwordHash, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default);

    /// <summary>Sets DeletedAt; the row stays so that logs keep the name.</summary>
    Task<UserWriteError?> SoftDeleteUserAsync(Guid userId, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default);
}

public sealed record UserListRow(Guid Id, string Username, string FullName, string? Email, string Role, string? FloorCode, string? FloorName,
    bool IsActive, bool IsFixed, bool MustChangePassword, bool HasOpenResetRequest, DateTime? LastLoginAt, DateTime CreatedAt);

public sealed record RoleRecord(Guid Id, string Name);
public sealed record ZoneRecord(Guid Id, string Code, bool IsActive);

public sealed record UserCreateRecord(Guid Id, string Username, string PasswordHash, string FullName, string? Email, Guid RoleId, Guid? ZoneId,
    bool MustChangePassword, DateTime CreatedAt);

public enum UserWriteError
{
    UserNotFound,
    UsernameTaken,
    ProtectedAdmin
}
