using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Auth.DTOs;
using RobotMissionMS.Business.Features.Auth.Services;
using RobotMissionMS.Business.Features.Users.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController(IAuthService authService, IUserService users, IOperationsRealtimePublisher realtime,
    RobotMissionDbContext db, TimeProvider clock, LoginThrottle throttle) : ControllerBase
{
    private Guid UserId => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);

    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<ActionResult<FrontendAuthSessionResponse>> Login([FromBody] LoginRequest request, CancellationToken cancellationToken)
    {
        // Too many wrong passwords for this username: refuse before checking the password again.
        if (throttle.MinutesLocked(request?.Username) is { } minutes)
            return new FrontendProblem(429, "LOGIN_LOCKED",
                $"Sai mật khẩu quá {LoginThrottle.MaxFailures} lần. Hãy thử lại sau {minutes} phút hoặc dùng \"Quên mật khẩu\".").ToResult();
        var result = await authService.LoginAsync(request!, cancellationToken);
        if (result.Error == LoginError.InvalidCredentials) throttle.Failed(request!.Username);
        else if (result.Error is null) throttle.Succeeded(request!.Username);
        if (result.ResetRequestCancelled) await realtime.PublishResetRequestsChangedAsync();
        return await SessionAsync(result.Response, result.Error is { } error ? FrontendProblems.From(error) : null, cancellationToken);
    }

    [AllowAnonymous]
    [HttpPost("refresh")]
    public async Task<ActionResult<FrontendAuthSessionResponse>> Refresh([FromBody] RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.RefreshAsync(request, cancellationToken);
        return await SessionAsync(result.Response, result.Error is { } error ? FrontendProblems.From(error) : null, cancellationToken);
    }

    [Authorize]
    [HttpPost("change-password")]
    public async Task<ActionResult<FrontendAuthSessionResponse>> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.ChangePasswordAsync(UserId, request, cancellationToken);
        return await SessionAsync(result.Response, result.Error is { } error ? FrontendProblems.From(error) : null, cancellationToken);
    }

    [AllowAnonymous]
    [HttpPost("forgot-password")]
    [EnableRateLimiting("forgot-password")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.ForgotPasswordAsync(request, cancellationToken);
        if (result.CreatedCode is not null)
            await realtime.PublishResetRequestedAsync(await db.PasswordResetRequests.CountAsync(value => value.Status == PasswordResetRequestStatus.Open, cancellationToken));
        return Accepted(new { accepted = true });
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RefreshTokenRequest? request,
        CancellationToken cancellationToken)
    {
        LogoutResult result;
        if (!string.IsNullOrWhiteSpace(request?.RefreshToken))
            result = await authService.LogoutAsync(request, cancellationToken);
        else if (Guid.TryParse(User.FindFirstValue("sid"), out var familyId))
            result = await authService.LogoutCurrentSessionAsync(UserId, familyId, cancellationToken);
        else
            return FrontendProblems.Unauthenticated.ToResult();
        return result.IsSuccess ? Ok(new { ok = true }) : FrontendProblems.Validation.ToResult();
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<ActionResult<FrontendAuthMeResponse>> Me(CancellationToken cancellationToken)
    {
        var current = await authService.GetCurrentUserAsync(UserId, cancellationToken);
        var user = current is null ? null : await users.GetUserAsync(UserId, cancellationToken);
        if (current is null || user is null) return FrontendProblems.Unauthenticated.ToResult();
        return Ok(new FrontendAuthMeResponse
        {
            User = user.ToFrontend(user.Id, clock.GetUtcNow()),
            MustChangePassword = user.MustChangePassword,
            Role = user.Role,
            PasswordRules = FrontendAuthContractMapper.PasswordRules,
            Screens = current.Screens,
            ReadOnlyScreens = current.ReadOnlyScreens,
            PendingResetRequests = user.Role == "ADMIN"
                ? await db.PasswordResetRequests.AsNoTracking()
                    .CountAsync(value => value.Status == PasswordResetRequestStatus.Open && value.User.DeletedAt == null, cancellationToken)
                : 0
        });
    }

    [AllowAnonymous]
    [HttpGet("password-rules")]
    public ActionResult<PasswordRulesResponse> PasswordRules() => Ok(new PasswordRulesResponse { Rules = FrontendAuthContractMapper.PasswordRules });

    private async Task<ActionResult<FrontendAuthSessionResponse>> SessionAsync(AuthResponse? response, FrontendProblem? problem, CancellationToken cancellationToken)
    {
        if (response is null) return problem!.ToResult();
        var user = await users.GetUserAsync(response.User.Id, cancellationToken);
        if (user is null) return FrontendProblems.Unauthenticated.ToResult();
        return Ok(response.ToFrontendSession(user.ToFrontend(user.Id, clock.GetUtcNow())));
    }
}
