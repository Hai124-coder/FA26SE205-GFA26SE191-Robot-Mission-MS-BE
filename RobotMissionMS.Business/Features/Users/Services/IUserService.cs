using RobotMissionMS.Business.Features.Users.DTOs;

namespace RobotMissionMS.Business.Features.Users.Services;

/// <summary>Accounts are addressed by username (case-insensitive); deleted accounts do not exist.</summary>
public interface IUserService
{
    Task<UserListItemResponse?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<UserListResponse> GetUsersAsync(UserListQuery query, CancellationToken cancellationToken = default);
    Task<UserResult<UserWithPassword>> CreateUserAsync(Guid actorId, CreateUserRequest request, CancellationToken cancellationToken = default);
    Task<UserResult<UserChange>> UpdateUserAsync(Guid actorId, string username, UpdateUserRequest request, CancellationToken cancellationToken = default);
    Task<UserResult<UserListItemResponse>> UpdateUserStatusAsync(Guid actorId, string username, bool active, CancellationToken cancellationToken = default);
    Task<UserResult<UserWithPassword>> ResetUserPasswordAsync(Guid actorId, string username, CancellationToken cancellationToken = default);
    Task<UserError?> DeleteUserAsync(Guid actorId, string username, CancellationToken cancellationToken = default);
}
