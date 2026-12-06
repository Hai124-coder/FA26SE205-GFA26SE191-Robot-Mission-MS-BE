using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using RobotMissionMS.Api.Contracts;

namespace RobotMissionMS.Api.Authorization;

/// <summary>
/// Stops a signed-in account that is locked or still has a temporary password, on every path including the hub.
/// Public endpoints (login, refresh...) are not affected by a stale token sent along.
/// </summary>
public sealed class MustChangePasswordMiddleware(RequestDelegate next)
{
    private static readonly PathString[] AllowedPaths = ["/api/v1/auth/change-password", "/api/v1/auth/me", "/api/v1/auth/logout"];

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true && context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            if (context.User.FindFirstValue(CurrentUserClaimsTransformation.LockedClaim) == "true")
            {
                await FrontendProblems.AccountLocked.WriteAsync(context);
                return;
            }
            if (context.User.FindFirstValue("rmms:must-change-password") == "true"
                && !AllowedPaths.Any(path => context.Request.Path.StartsWithSegments(path)))
            {
                await FrontendProblems.PasswordChangeRequired.WriteAsync(context);
                return;
            }
        }
        await next(context);
    }
}
