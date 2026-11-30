using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Users.DTOs;
using RobotMissionMS.Business.Features.Users.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>{id} is the username.</summary>
[ApiController]
[Route("api/v1/users")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public sealed class UsersController(IUserService users, IOperationsRealtimePublisher realtime, TimeProvider clock) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);

    [HttpGet]
    public async Task<ActionResult<FrontendUsersResponse>> GetUsers([FromQuery] UserListQuery query, CancellationToken cancellationToken) =>
        Ok((await users.GetUsersAsync(query, cancellationToken)).ToFrontend(ActorId, clock.GetUtcNow()));

    [HttpPost]
    public async Task<ActionResult<FrontendUserPassword>> CreateUser([FromBody] CreateUserRequest request, CancellationToken cancellationToken)
    {
        var result = await users.CreateUserAsync(ActorId, request, cancellationToken);
        if (result.Error is { } error) return FrontendProblems.From(error).ToResult();
        return Created($"/api/v1/users/{result.Value!.User.Username}", new FrontendUserPassword(Map(result.Value.User), result.Value.TempPassword));
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<FrontendUserMutation>> UpdateUser(string id, [FromBody] UpdateUserRequest request, CancellationToken cancellationToken)
    {
        var result = await users.UpdateUserAsync(ActorId, id, request, cancellationToken);
        if (result.Error is { } error) return FrontendProblems.From(error).ToResult();
        return Ok(new FrontendUserMutation(Map(result.Value!.User), result.Value.Changed));
    }

    [HttpPatch("{id}/status")]
    public async Task<ActionResult<FrontendUserResponse>> UpdateUserStatus(string id, [FromBody] UpdateUserStatusRequest request, CancellationToken cancellationToken)
    {
        var result = await users.UpdateUserStatusAsync(ActorId, id, request.Active!.Value, cancellationToken);
        if (result.Error is { } error) return FrontendProblems.From(error).ToResult();
        return Ok(new FrontendUserResponse(Map(result.Value!)));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteUser(string id, CancellationToken cancellationToken)
    {
        if (await users.DeleteUserAsync(ActorId, id, cancellationToken) is { } error) return FrontendProblems.From(error).ToResult();
        await realtime.PublishResetRequestsChangedAsync();
        return Ok(new { ok = true });
    }

    [HttpPost("{id}/reset-password")]
    public async Task<ActionResult<FrontendUserPassword>> ResetUserPassword(string id, CancellationToken cancellationToken)
    {
        var result = await users.ResetUserPasswordAsync(ActorId, id, cancellationToken);
        if (result.Error is { } error) return FrontendProblems.From(error).ToResult();
        await realtime.PublishResetRequestsChangedAsync();
        return Ok(new FrontendUserPassword(Map(result.Value!.User), result.Value.TempPassword));
    }

    private FrontendUser Map(UserListItemResponse user) => user.ToFrontend(ActorId, clock.GetUtcNow());
}
