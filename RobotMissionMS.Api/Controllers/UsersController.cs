using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Users.DTOs;
using RobotMissionMS.Business.Features.Users.Services;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/users")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public sealed class UsersController(IUserService userService, RobotMissionDbContext db) : ControllerBase
{
    [HttpPost("{id:guid}/reset-password")]
    [ProducesResponseType(typeof(UserListItemResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FrontendUserPassword>> ResetUserPassword(
        Guid id,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var resetByUserId))
            return Unauthorized();

        var result = await userService.ResetUserPasswordAsync(resetByUserId, id, new ResetUserPasswordRequest(), cancellationToken);
        if (result.IsSuccess)
        {
            var response = result.Response!;
            return Ok(new FrontendUserPassword(response.ToFrontendUser(resetByUserId), response.TempPassword!));
        }

        return result.Error switch
        {
            ResetUserPasswordError.InvalidRequest => Problem(
                type: "USERS_INVALID_PASSWORD_RESET_REQUEST",
                title: "The password reset request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            ResetUserPasswordError.UserNotFound => Problem(
                type: "USERS_NOT_FOUND",
                title: "The requested user was not found.",
                statusCode: StatusCodes.Status404NotFound),
            ResetUserPasswordError.CannotResetSelf => Problem(type: "ADMIN_CANNOT_RESET_SELF", statusCode: StatusCodes.Status400BadRequest),
            _ => throw new InvalidOperationException("User service returned an invalid password-reset result.")
        };
    }

    [HttpPatch("{id:guid}/status")]
    [ProducesResponseType(typeof(UserListItemResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FrontendUserMutation>> UpdateUserStatus(
        Guid id,
        [FromBody] UpdateUserStatusRequest request,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var updatedByUserId))
            return Unauthorized();

        var result = await userService.UpdateUserStatusAsync(updatedByUserId, id, request, cancellationToken);
        if (result.IsSuccess)
            return Ok(new FrontendUserMutation(result.Response!.ToFrontendUser(updatedByUserId), true));

        return result.Error switch
        {
            UpdateUserStatusError.InvalidRequest => Problem(
                type: "USERS_INVALID_STATUS_REQUEST",
                title: "The user status request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            UpdateUserStatusError.UserNotFound => Problem(
                type: "USERS_NOT_FOUND",
                title: "The requested user was not found.",
                statusCode: StatusCodes.Status404NotFound),
            _ => throw new InvalidOperationException("User service returned an invalid status result.")
        };
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(UserListItemResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FrontendUserMutation>> UpdateUser(
        Guid id,
        [FromBody] UpdateUserRequest request,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var updatedByUserId))
            return Unauthorized();

        var result = await userService.UpdateUserAsync(updatedByUserId, id, request, cancellationToken);
        if (result.IsSuccess)
            return Ok(new FrontendUserMutation(result.Response!.ToFrontendUser(updatedByUserId), true));

        return result.Error switch
        {
            UpdateUserError.InvalidRequest => Problem(
                type: "USERS_INVALID_UPDATE_REQUEST",
                title: "The user update request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            UpdateUserError.UserNotFound => Problem(
                type: "USERS_NOT_FOUND",
                title: "The requested user was not found.",
                statusCode: StatusCodes.Status404NotFound),
            UpdateUserError.RoleNotFound => Problem(
                type: "USERS_ROLE_NOT_FOUND",
                title: "The requested role does not exist.",
                statusCode: StatusCodes.Status400BadRequest),
            UpdateUserError.OperatorFloorRequired => Problem(type: "USERS_OPERATOR_FLOOR_REQUIRED", title: "An Operator must have a floor.", statusCode: 400),
            UpdateUserError.NonOperatorFloorForbidden => Problem(type: "USERS_NON_OPERATOR_FLOOR_FORBIDDEN", title: "Only an Operator can have a floor.", statusCode: 400),
            UpdateUserError.FloorNotFound => Problem(type: "FLOORS_NOT_FOUND", title: "The floor was not found.", statusCode: 400),
            UpdateUserError.FloorInactive => Problem(type: "FLOORS_INACTIVE", title: "The floor is inactive.", statusCode: 409),
            _ => throw new InvalidOperationException("User service returned an invalid update result.")
        };
    }

    [HttpPost]
    [ProducesResponseType(typeof(UserListItemResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendUserPassword>> CreateUser(
        [FromBody] CreateUserRequest request,
        CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var createdByUserId))
            return Unauthorized();

        var result = await userService.CreateUserAsync(createdByUserId, request, cancellationToken);
        if (result.IsSuccess)
        {
            return Created($"/api/v1/users/{result.Response!.Id:D}",
                new FrontendUserPassword(result.Response.ToFrontendUser(createdByUserId), result.Response.TempPassword!));
        }

        return result.Error switch
        {
            CreateUserError.InvalidRequest => Problem(
                type: "USERS_INVALID_CREATE_REQUEST",
                title: "The user creation request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            CreateUserError.UsernameAlreadyExists => Problem(
                type: "USERS_USERNAME_ALREADY_EXISTS",
                title: "The username is already in use.",
                statusCode: StatusCodes.Status409Conflict),
            CreateUserError.RoleNotFound => Problem(
                type: "USERS_ROLE_NOT_FOUND",
                title: "The requested role does not exist.",
                statusCode: StatusCodes.Status400BadRequest),
            CreateUserError.OperatorFloorRequired => Problem(type: "USERS_OPERATOR_FLOOR_REQUIRED", title: "An Operator must have a floor.", statusCode: 400),
            CreateUserError.NonOperatorFloorForbidden => Problem(type: "USERS_NON_OPERATOR_FLOOR_FORBIDDEN", title: "Only an Operator can have a floor.", statusCode: 400),
            CreateUserError.FloorNotFound => Problem(type: "FLOORS_NOT_FOUND", title: "The floor was not found.", statusCode: 400),
            CreateUserError.FloorInactive => Problem(type: "FLOORS_INACTIVE", title: "The floor is inactive.", statusCode: 409),
            _ => throw new InvalidOperationException("User service returned an invalid create result.")
        };
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteUser(Guid id, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var deletedByUserId)) return Unauthorized();
        var result = await userService.DeleteUserAsync(deletedByUserId, id, cancellationToken);
        if (result.IsSuccess) return Ok(new { ok = true });
        return result.Error switch
        {
            DeleteUserError.InvalidRequest => Problem(type: "USERS_INVALID_DELETE_REQUEST", statusCode: 400),
            DeleteUserError.UserNotFound => Problem(type: "USERS_NOT_FOUND", statusCode: 404),
            DeleteUserError.CannotDeleteSelf => Problem(type: "ADMIN_CANNOT_DELETE_SELF", statusCode: 400),
            DeleteUserError.LastActiveAdmin => Problem(type: "ADMIN_FIXED", statusCode: 409),
            _ => throw new InvalidOperationException("User service returned an invalid deletion result.")
        };
    }

    [HttpGet]
    [ProducesResponseType(typeof(PagedResponse<UserListItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<FrontendUsersResponse>> GetUsers(
        [FromQuery] UserListQuery query,
        CancellationToken cancellationToken)
    {
        var result = await userService.GetUsersAsync(query, cancellationToken);
        if (result.IsSuccess)
        {
            var summaries = await db.Users.AsNoTracking().Select(user => new { user.Role.Name, user.IsActive }).ToListAsync(cancellationToken);
            var roles = new[] { "ADMIN", "OPERATOR", "SUPERVISOR" };
            var counts = roles.Select(role =>
            {
                var users = summaries.Where(user => string.Equals(user.Name, role, StringComparison.OrdinalIgnoreCase)).ToList();
                return new FrontendUserCount(role, users.Count, users.Count(user => user.IsActive), users.Count(user => !user.IsActive));
            }).ToList();
            var currentUserId = Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id) ? id : (Guid?)null;
            return Ok(result.Response!.ToFrontendUsers(counts, currentUserId));
        }

        return result.Error switch
        {
            UserListError.InvalidQuery => Problem(
                type: "USERS_INVALID_LIST_QUERY",
                title: "The user list query is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            _ => throw new InvalidOperationException("User service returned an invalid list result.")
        };
    }
}
