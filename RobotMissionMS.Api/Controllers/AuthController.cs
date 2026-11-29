using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using RobotMissionMS.Business.Features.Auth.DTOs;
using RobotMissionMS.Business.Features.Auth.Services;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using Microsoft.EntityFrameworkCore;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController(IAuthService authService, RobotMissionDbContext db) : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("login")]
    [ProducesResponseType(typeof(FrontendAuthSessionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<FrontendAuthSessionResponse>> Login(
        [FromBody] LoginRequest request,
        CancellationToken cancellationToken)
    {
        var result = await authService.LoginAsync(request, cancellationToken);
        if (result.IsSuccess)
        {
            var response = result.Response!;
            return Ok(response.ToFrontendSession(await FloorNameAsync(response.User.Floor, cancellationToken)));
        }

        return result.Error switch
        {
            LoginError.InvalidRequest => Problem(
                type: "AUTH_INVALID_REQUEST",
                title: "The login request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            LoginError.InvalidCredentials => Problem(
                type: "INVALID_CREDENTIALS",
                title: "Invalid username or password.",
                statusCode: StatusCodes.Status401Unauthorized),
            LoginError.AccountInactive => Problem(
                type: "ACCOUNT_LOCKED",
                title: "This account is inactive.",
                statusCode: StatusCodes.Status403Forbidden),
            _ => throw new InvalidOperationException("Auth service returned an invalid login result.")
        };
    }

    [AllowAnonymous]
    [HttpPost("refresh")]
    [ProducesResponseType(typeof(FrontendAuthSessionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<FrontendAuthSessionResponse>> Refresh(
        [FromBody] RefreshTokenRequest request,
        CancellationToken cancellationToken)
    {
        var result = await authService.RefreshAsync(request, cancellationToken);
        if (result.IsSuccess)
        {
            var response = result.Response!;
            return Ok(response.ToFrontendSession(await FloorNameAsync(response.User.Floor, cancellationToken)));
        }

        return result.Error switch
        {
            RefreshError.InvalidRequest => Problem(
                type: "AUTH_INVALID_REFRESH_REQUEST",
                title: "The refresh request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            RefreshError.InvalidRefreshToken => Problem(
                type: "AUTH_INVALID_REFRESH_TOKEN",
                title: "The refresh token is invalid or expired.",
                statusCode: StatusCodes.Status401Unauthorized),
            RefreshError.AccountInactive => Problem(
                type: "ACCOUNT_LOCKED",
                title: "This account is inactive.",
                statusCode: StatusCodes.Status403Forbidden),
            RefreshError.PasswordChangeRequired => Problem(type: "PASSWORD_CHANGE_REQUIRED", title: "A password change is required.", statusCode: StatusCodes.Status403Forbidden),
            _ => throw new InvalidOperationException("Auth service returned an invalid refresh result.")
        };
    }

    [Authorize]
    [HttpPost("change-password")]
    public async Task<ActionResult<FrontendAuthSessionResponse>> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId)) return Unauthorized();
        var result = await authService.ChangePasswordAsync(userId, request, cancellationToken);
        if (result.IsSuccess)
        {
            var response = result.Response!;
            return Ok(response.ToFrontendSession(await FloorNameAsync(response.User.Floor, cancellationToken)));
        }
        return result.Error switch
        {
            ChangePasswordError.InvalidRequest => Problem(type: "AUTH_INVALID_CHANGE_PASSWORD_REQUEST", statusCode: 400),
            ChangePasswordError.WrongCurrentPassword => Problem(type: "WRONG_CURRENT_PASSWORD", statusCode: 400),
            ChangePasswordError.WeakPassword => Problem(type: "WEAK_PASSWORD", statusCode: 400),
            ChangePasswordError.PasswordSameAsOld => Problem(type: "PASSWORD_SAME_AS_OLD", statusCode: 400),
            _ => Unauthorized()
        };
    }

    [AllowAnonymous]
    [HttpPost("forgot-password")]
    [EnableRateLimiting("forgot-password")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.ForgotPasswordAsync(request, cancellationToken);
        if (result.InvalidRequest) return Problem(type: "AUTH_INVALID_FORGOT_PASSWORD_REQUEST", statusCode: 400);
        return Accepted(new { message = "If the account is eligible, the request has been recorded." });
    }

    [Authorize]
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Logout(
        [FromBody] RefreshTokenRequest? request,
        CancellationToken cancellationToken)
    {
        LogoutResult result;
        if (!string.IsNullOrWhiteSpace(request?.RefreshToken))
            result = await authService.LogoutAsync(request, cancellationToken);
        else if (Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId)
                 && Guid.TryParse(User.FindFirstValue("sid"), out var familyId))
            result = await authService.LogoutCurrentSessionAsync(userId, familyId, cancellationToken);
        else
            return Unauthorized();
        if (result.IsSuccess)
            return Ok(new { ok = true });

        return result.Error switch
        {
            LogoutError.InvalidRequest => Problem(
                type: "AUTH_INVALID_LOGOUT_REQUEST",
                title: "The logout request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            _ => throw new InvalidOperationException("Auth service returned an invalid logout result.")
        };
    }

    [Authorize]
    [HttpGet("me")]
    [ProducesResponseType(typeof(FrontendAuthMeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<FrontendAuthMeResponse>> Me(CancellationToken cancellationToken)
    {
        var subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
            return Unauthorized();

        var user = await authService.GetCurrentUserAsync(userId, cancellationToken);
        if (user is null) return Unauthorized();
        var pendingResetRequests = user.Role == "ADMIN"
            ? await db.PasswordResetRequests.AsNoTracking().CountAsync(value => value.Status == PasswordResetRequestStatus.Open, cancellationToken)
            : 0;
        return Ok(new FrontendAuthMeResponse
        {
            User = user.ToFrontendUser(await FloorNameAsync(user.Floor, cancellationToken)),
            MustChangePassword = user.MustChangePassword,
            PasswordRules = FrontendAuthContractMapper.PasswordRules,
            Screens = user.Screens,
            ReadOnlyScreens = user.ReadOnlyScreens,
            PendingResetRequests = pendingResetRequests
        });
    }

    [AllowAnonymous]
    [HttpGet("password-rules")]
    [ProducesResponseType(typeof(PasswordRulesResponse), StatusCodes.Status200OK)]
    public ActionResult<PasswordRulesResponse> PasswordRules() => Ok(new PasswordRulesResponse
    {
        Rules = FrontendAuthContractMapper.PasswordRules
    });

    private async Task<string?> FloorNameAsync(string? floorCode, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(floorCode)
            ? null
            : await db.Zones.AsNoTracking().Where(zone => zone.Code == floorCode)
                .Select(zone => zone.Name).SingleOrDefaultAsync(cancellationToken);
}
