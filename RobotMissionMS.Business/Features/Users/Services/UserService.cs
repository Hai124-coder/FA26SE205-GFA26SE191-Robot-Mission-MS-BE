using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using RobotMissionMS.Business.Features.Auth.Security;
using RobotMissionMS.Business.Features.Users.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Users.Services;

/// <summary>Rules and their order follow the frontend mock (users.js).</summary>
public sealed partial class UserService(IUserRepository repository, IPasswordService passwords,
    ITemporaryPasswordGenerator temporaryPasswords, IUserConnections connections, TimeProvider clock) : IUserService
{
    private const string AdminRole = "ADMIN";
    private const string OperatorRole = "OPERATOR";

    public async Task<UserListItemResponse?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await repository.FindUserByIdAsync(userId, cancellationToken) is { } user ? await ToResponseAsync(user, cancellationToken) : null;

    public async Task<UserListResponse> GetUsersAsync(UserListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var all = await repository.GetUsersAsync(cancellationToken);
        var admins = all.Count(IsActiveAdmin);
        var items = all
            .Where(user => string.IsNullOrWhiteSpace(query.Role) || string.Equals(user.Role, query.Role, StringComparison.OrdinalIgnoreCase))
            .Where(user => string.IsNullOrWhiteSpace(query.Floor) || string.Equals(user.FloorCode, query.Floor, StringComparison.OrdinalIgnoreCase))
            .Where(user => query.Active is null || user.IsActive == query.Active)
            .Select(user => ToResponse(user, admins)).ToList();
        var counts = all.GroupBy(user => user.Role, StringComparer.OrdinalIgnoreCase)
            .Select(group => new UserRoleCount(group.Key, group.Count(), group.Count(user => user.IsActive))).ToList();
        return new UserListResponse(items, counts, all.Count);
    }

    public async Task<UserResult<UserWithPassword>> CreateUserAsync(Guid actorId, CreateUserRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = request.FullName?.Trim() ?? string.Empty;
        var username = request.Username?.Trim() ?? string.Empty;
        if (name.Length == 0) return UserError.NameRequired;
        if (name.Length > 200 || request.Email is { } email && (email.Length > 100 || !new EmailAddressAttribute().IsValid(email)))
            return UserError.InvalidRequest;
        var role = await FindRoleAsync(request.Role, cancellationToken);
        if (role is null || role.Name == AdminRole) return UserError.SingleAdmin;
        if (!UsernamePattern().IsMatch(username)) return UserError.UsernameInvalid;
        if (await repository.UsernameExistsAsync(username, cancellationToken)) return UserError.UsernameTaken;
        var zone = await FindFloorAsync(role, request.Floor, cancellationToken);
        if (role.Name == OperatorRole && zone is null) return UserError.FloorRequired;

        var now = Now();
        var id = Guid.NewGuid();
        var temporaryPassword = temporaryPasswords.Generate();
        var hash = passwords.HashPassword(new User { Id = id, Username = username }, temporaryPassword);
        var error = await repository.CreateUserAsync(
            new UserCreateRecord(id, username, hash, name, request.Email, role.Id, zone?.Id, true, now), actorId, now, cancellationToken);
        if (error is not null) return UserError.UsernameTaken;
        return new UserWithPassword(await ReadAsync(id, cancellationToken), temporaryPassword);
    }

    public async Task<UserResult<UserChange>> UpdateUserAsync(Guid actorId, string username, UpdateUserRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var user = await repository.FindUserByUsernameAsync(username, cancellationToken);
        if (user is null) return UserError.NotFound;
        var name = request.FullName?.Trim() ?? string.Empty;
        if (name.Length == 0) return UserError.NameRequired;
        if (name.Length > 200) return UserError.InvalidRequest;
        var role = await FindRoleAsync(request.Role, cancellationToken);
        if (role is null) return UserError.RoleInvalid;
        if (role.Name == AdminRole && user.Role != AdminRole) return UserError.SingleAdmin;
        var roleChanged = role.Name != user.Role;
        if (roleChanged)
        {
            if (actorId == user.Id) return UserError.SelfRole;
            if (IsLastAdmin(user, await repository.CountActiveAdminsAsync(cancellationToken))) return UserError.ProtectedAdminRole;
        }
        var zone = await FindFloorAsync(role, request.Floor, cancellationToken);
        if (role.Name == OperatorRole && zone is null) return UserError.FloorRequired;
        if (name == user.FullName && !roleChanged && zone?.Code == user.FloorCode)
            return new UserChange(await ToResponseAsync(user, cancellationToken), false);

        var error = await repository.UpdateUserAsync(user.Id, name, role.Id, zone?.Id, actorId, Now(), cancellationToken);
        if (error is not null) return error == UserWriteError.ProtectedAdmin ? UserError.ProtectedAdminRole : UserError.NotFound;
        return new UserChange(await ReadAsync(user.Id, cancellationToken), true);
    }

    public async Task<UserResult<UserListItemResponse>> UpdateUserStatusAsync(Guid actorId, string username, bool active, CancellationToken cancellationToken = default)
    {
        var user = await repository.FindUserByUsernameAsync(username, cancellationToken);
        if (user is null) return UserError.NotFound;
        if (actorId == user.Id) return UserError.SelfLock;
        var error = await repository.UpdateUserStatusAsync(user.Id, active, actorId, Now(), cancellationToken);
        if (error is not null) return error == UserWriteError.ProtectedAdmin ? UserError.ProtectedAdminLock : UserError.NotFound;
        if (!active) connections.CloseAll(user.Id);
        return await ReadAsync(user.Id, cancellationToken);
    }

    public async Task<UserResult<UserWithPassword>> ResetUserPasswordAsync(Guid actorId, string username, CancellationToken cancellationToken = default)
    {
        var user = await repository.FindUserByUsernameAsync(username, cancellationToken);
        if (user is null) return UserError.NotFound;
        if (actorId == user.Id) return UserError.UseChangePassword;
        var temporaryPassword = temporaryPasswords.Generate();
        var hash = passwords.HashPassword(new User { Id = user.Id, Username = user.Username }, temporaryPassword);
        if (await repository.ResetUserPasswordAsync(user.Id, hash, actorId, Now(), cancellationToken) is not null) return UserError.NotFound;
        return new UserWithPassword(await ReadAsync(user.Id, cancellationToken), temporaryPassword);
    }

    public async Task<UserError?> DeleteUserAsync(Guid actorId, string username, CancellationToken cancellationToken = default)
    {
        var user = await repository.FindUserByUsernameAsync(username, cancellationToken);
        if (user is null) return UserError.NotFound;
        if (actorId == user.Id) return UserError.ProtectedDelete;
        var error = await repository.SoftDeleteUserAsync(user.Id, actorId, Now(), cancellationToken);
        if (error is not null) return error == UserWriteError.ProtectedAdmin ? UserError.ProtectedDelete : UserError.NotFound;
        connections.CloseAll(user.Id);
        return null;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{3,32}\z")]
    private static partial Regex UsernamePattern();

    private DateTime Now()
    {
        // PostgreSQL keeps microseconds.
        var utc = clock.GetUtcNow().UtcDateTime;
        return new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc);
    }

    private async Task<RoleRecord?> FindRoleAsync(string? role, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(role) ? null : await repository.FindRoleByNameAsync(role, cancellationToken);

    // Only an Operator has a floor; a floor sent for another role is ignored.
    private async Task<ZoneRecord?> FindFloorAsync(RoleRecord role, string? floor, CancellationToken cancellationToken)
    {
        if (role.Name != OperatorRole || string.IsNullOrWhiteSpace(floor)) return null;
        var zone = await repository.FindZoneByCodeAsync(floor.Trim(), cancellationToken);
        return zone is { IsActive: true } ? zone : null;
    }

    private static bool IsActiveAdmin(UserListRow user) => user.IsActive && user.Role == AdminRole;

    private static bool IsLastAdmin(UserListRow user, int activeAdmins) => user.IsFixed || (IsActiveAdmin(user) && activeAdmins <= 1);

    private async Task<UserListItemResponse> ReadAsync(Guid userId, CancellationToken cancellationToken) =>
        await GetUserAsync(userId, cancellationToken) ?? throw new InvalidOperationException("The account was deleted by another request.");

    private async Task<UserListItemResponse> ToResponseAsync(UserListRow user, CancellationToken cancellationToken) =>
        ToResponse(user, await repository.CountActiveAdminsAsync(cancellationToken));

    private static UserListItemResponse ToResponse(UserListRow user, int activeAdmins) => new()
    {
        Id = user.Id, Username = user.Username, FullName = user.FullName, Email = user.Email, Role = user.Role,
        Floor = user.FloorCode, FloorName = user.FloorName, IsActive = user.IsActive, MustChangePassword = user.MustChangePassword,
        HasOpenResetRequest = user.HasOpenResetRequest, IsFixed = user.IsFixed, IsLastAdmin = IsLastAdmin(user, activeAdmins),
        LastLoginAt = user.LastLoginAt, CreatedAt = user.CreatedAt
    };
}
