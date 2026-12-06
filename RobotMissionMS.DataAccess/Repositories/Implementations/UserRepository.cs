using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Npgsql;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.DataAccess.Repositories.Implementations;

public sealed class UserRepository(RobotMissionDbContext db) : IUserRepository
{
    private const string AdminRole = "ADMIN";

    private IQueryable<User> Existing => db.Users.AsNoTracking().Where(user => user.DeletedAt == null);

    private IQueryable<UserListRow> ToRows(IQueryable<User> users) => users.Select(user => new UserListRow(
        user.Id, user.Username, user.FullName, user.Email, user.Role.Name,
        user.Zone == null ? null : user.Zone.Code, user.Zone == null ? null : user.Zone.Name,
        user.IsActive, user.IsFixed, user.MustChangePassword,
        db.PasswordResetRequests.Any(request => request.UserId == user.Id && request.Status == PasswordResetRequestStatus.Open),
        user.LastLoginAt, user.CreatedAt));

    public async Task<IReadOnlyList<UserListRow>> GetUsersAsync(CancellationToken cancellationToken = default) =>
        await ToRows(Existing.OrderBy(user => user.CreatedAt).ThenBy(user => user.Id)).ToListAsync(cancellationToken);

    public Task<UserListRow?> FindUserByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
        ToRows(Existing.Where(user => user.Id == userId)).SingleOrDefaultAsync(cancellationToken);

    public Task<UserListRow?> FindUserByUsernameAsync(string username, CancellationToken cancellationToken = default) =>
        ToRows(Existing.Where(user => user.Username.ToLower() == username.ToLower())).SingleOrDefaultAsync(cancellationToken);

    public Task<bool> UsernameExistsAsync(string username, CancellationToken cancellationToken = default) =>
        Existing.AnyAsync(user => user.Username.ToLower() == username.ToLower(), cancellationToken);

    public Task<int> CountActiveAdminsAsync(CancellationToken cancellationToken = default) =>
        Existing.CountAsync(user => user.IsActive && user.Role.Name == AdminRole, cancellationToken);

    public Task<RoleRecord?> FindRoleByNameAsync(string roleName, CancellationToken cancellationToken = default) =>
        db.Roles.AsNoTracking().Where(role => role.Name == roleName)
            .Select(role => new RoleRecord(role.Id, role.Name)).SingleOrDefaultAsync(cancellationToken);

    public Task<ZoneRecord?> FindZoneByCodeAsync(string zoneCode, CancellationToken cancellationToken = default) =>
        db.Zones.AsNoTracking().Where(zone => zone.Code == zoneCode)
            .Select(zone => new ZoneRecord(zone.Id, zone.Code, zone.IsActive)).SingleOrDefaultAsync(cancellationToken);

    public async Task<UserWriteError?> CreateUserAsync(UserCreateRecord user, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        db.Users.Add(new User
        {
            Id = user.Id, Username = user.Username, PasswordHash = user.PasswordHash, FullName = user.FullName, Email = user.Email,
            IsActive = true, MustChangePassword = user.MustChangePassword, RoleId = user.RoleId, ZoneId = user.ZoneId, CreatedAt = user.CreatedAt
        });
        AddLog(actorId, occurredAtUtc, "USER_CREATED", $"User:{user.Id:D}");
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "Users_Username_active_key" })
        {
            db.ChangeTracker.Clear();
            return UserWriteError.UsernameTaken;
        }
    }

    public Task<UserWriteError?> UpdateUserAsync(Guid userId, string fullName, Guid roleId, Guid? zoneId, Guid actorId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default) =>
        WriteAsync(userId, actorId, occurredAtUtc, "USER_UPDATED", $"User:{userId:D}", user => user.RoleId != roleId, setters => setters
            .SetProperty(user => user.FullName, fullName)
            .SetProperty(user => user.RoleId, roleId)
            .SetProperty(user => user.ZoneId, zoneId), null, cancellationToken);

    public Task<UserWriteError?> UpdateUserStatusAsync(Guid userId, bool isActive, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default) =>
        WriteAsync(userId, actorId, occurredAtUtc, "USER_STATUS_CHANGED", $"User:{userId:D};Active:{isActive}", user => user.IsActive && !isActive,
            setters => setters.SetProperty(user => user.IsActive, isActive),
            isActive ? null : () => RevokeTokensAsync(userId, occurredAtUtc, cancellationToken), cancellationToken);

    public Task<UserWriteError?> ResetUserPasswordAsync(Guid userId, string passwordHash, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default) =>
        WriteAsync(userId, actorId, occurredAtUtc, "USER_PASSWORD_RESET", $"User:{userId:D}", _ => false, setters => setters
            .SetProperty(user => user.PasswordHash, passwordHash)
            .SetProperty(user => user.MustChangePassword, true), async () =>
            {
                await RevokeTokensAsync(userId, occurredAtUtc, cancellationToken);
                await CloseRequestsAsync(userId, PasswordResetRequestStatus.Done, actorId, occurredAtUtc, cancellationToken);
            }, cancellationToken);

    public Task<UserWriteError?> SoftDeleteUserAsync(Guid userId, Guid actorId, DateTime occurredAtUtc, CancellationToken cancellationToken = default) =>
        WriteAsync(userId, actorId, occurredAtUtc, "USER_DELETED", $"User:{userId:D}", _ => true, setters => setters
            .SetProperty(user => user.DeletedAt, (DateTime?)occurredAtUtc)
            .SetProperty(user => user.IsActive, false), async () =>
            {
                await RevokeTokensAsync(userId, occurredAtUtc, cancellationToken);
                await CloseRequestsAsync(userId, PasswordResetRequestStatus.Cancelled, actorId, occurredAtUtc, cancellationToken);
            }, cancellationToken);

    // Locks the account together with every active Administrator (in one order), so that two requests
    // at the same time cannot remove the last one.
    private async Task<UserWriteError?> WriteAsync(Guid userId, Guid actorId, DateTime occurredAtUtc, string action, string target,
        Func<User, bool> removesAdmin, Expression<Func<SetPropertyCalls<User>, SetPropertyCalls<User>>> setters,
        Func<Task>? also, CancellationToken cancellationToken)
    {
        if (occurredAtUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("The timestamp must be UTC.", nameof(occurredAtUtc));
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var adminRoleId = await db.Roles.AsNoTracking().Where(role => role.Name == AdminRole).Select(role => role.Id).SingleAsync(cancellationToken);
        var locked = await db.Users.FromSqlInterpolated($"""
            SELECT * FROM public."Users"
            WHERE "DeletedAt" IS NULL AND ("Id" = {userId} OR ("RoleId" = {adminRoleId} AND "IsActive"))
            ORDER BY "Id" FOR UPDATE
            """).AsNoTracking().ToListAsync(cancellationToken);
        var user = locked.SingleOrDefault(value => value.Id == userId);
        if (user is null) return UserWriteError.UserNotFound;
        var lastAdmin = user.RoleId == adminRoleId && user.IsActive && locked.Count(value => value.RoleId == adminRoleId && value.IsActive) <= 1;
        if (removesAdmin(user) && (user.IsFixed || lastAdmin)) return UserWriteError.ProtectedAdmin;

        await db.Users.Where(value => value.Id == userId).ExecuteUpdateAsync(setters, cancellationToken);
        if (also is not null) await also();
        AddLog(actorId, occurredAtUtc, action, target);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    private void AddLog(Guid actorId, DateTime occurredAtUtc, string action, string target) =>
        db.ActivityLogs.Add(new ActivityLog { UserId = actorId, Timestamp = occurredAtUtc, Action = action, TargetObject = target });

    private Task RevokeTokensAsync(Guid userId, DateTime at, CancellationToken cancellationToken) =>
        db.RefreshTokens.Where(token => token.UserId == userId && token.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAt, at), cancellationToken);

    private Task CloseRequestsAsync(Guid userId, PasswordResetRequestStatus status, Guid actorId, DateTime at, CancellationToken cancellationToken) =>
        db.PasswordResetRequests.Where(request => request.UserId == userId && request.Status == PasswordResetRequestStatus.Open)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(request => request.Status, status)
                .SetProperty(request => request.ProcessedAt, at)
                .SetProperty(request => request.ProcessedByUserId, actorId), cancellationToken);
}
