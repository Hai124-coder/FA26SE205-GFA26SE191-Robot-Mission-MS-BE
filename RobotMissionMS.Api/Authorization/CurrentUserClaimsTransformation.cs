using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Authorization;

/// <summary>
/// Replaces the JWT role with the user's current database role on every
/// authenticated request. A missing or deleted user becomes unauthenticated; a locked
/// user keeps no role and is stopped by MustChangePasswordMiddleware (403 ACCOUNT_LOCKED).
/// </summary>
public sealed class CurrentUserClaimsTransformation(RobotMissionDbContext db) : IClaimsTransformation
{
    public const string LockedClaim = "rmms:locked";

    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        var subject = principal.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
            return new ClaimsPrincipal(new ClaimsIdentity());

        var user = await db.Users.AsNoTracking().Include(x => x.Role).Include(x => x.Zone)
            .SingleOrDefaultAsync(x => x.Id == userId && x.DeletedAt == null);
        if (user is null || string.IsNullOrWhiteSpace(user.Role?.Name))
            return new ClaimsPrincipal(new ClaimsIdentity());

        var identity = principal.Identities.FirstOrDefault(x => x.IsAuthenticated);
        if (identity is null)
            return new ClaimsPrincipal(new ClaimsIdentity());

        foreach (var claim in identity.Claims.Where(x => x.Type == identity.RoleClaimType).ToArray())
            identity.RemoveClaim(claim);
        foreach (var claim in identity.Claims.Where(x => x.Type is LockedClaim or "rmms:floor").ToArray()) identity.RemoveClaim(claim);
        if (!user.IsActive)
        {
            identity.AddClaim(new Claim(LockedClaim, "true"));
            return principal;
        }
        identity.AddClaim(new Claim(identity.RoleClaimType, user.Role.Name));
        const string floorClaimType = "rmms:floor";
        foreach (var claim in identity.Claims.Where(x => x.Type == floorClaimType).ToArray()) identity.RemoveClaim(claim);
        if (string.Equals(user.Role.Name, "OPERATOR", StringComparison.OrdinalIgnoreCase) && user.Zone?.Code is { } floor)
            identity.AddClaim(new Claim(floorClaimType, floor));
        const string mustChangePasswordClaimType = "rmms:must-change-password";
        foreach (var claim in identity.Claims.Where(x => x.Type == mustChangePasswordClaimType).ToArray()) identity.RemoveClaim(claim);
        if (user.MustChangePassword) identity.AddClaim(new Claim(mustChangePasswordClaimType, "true"));
        return principal;
    }
}
