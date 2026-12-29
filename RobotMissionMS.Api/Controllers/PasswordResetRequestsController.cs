using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Controllers;

/// <summary>{id} is the request code (YM-100).</summary>
[ApiController]
[Route("api/v1/password-reset-requests")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public sealed class PasswordResetRequestsController(RobotMissionDbContext db, IOperationsRealtimePublisher realtime, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? status, CancellationToken cancellationToken)
    {
        PasswordResetRequestStatus? wanted = status?.Trim().ToUpperInvariant() switch
        {
            null or "" or "OPEN" => PasswordResetRequestStatus.Open,
            "DONE" => PasswordResetRequestStatus.Done,
            "REJECTED" => PasswordResetRequestStatus.Rejected,
            "CANCELLED" => PasswordResetRequestStatus.Cancelled,
            _ => null
        };
        if (wanted is null) return FrontendProblems.Validation.ToResult();
        var rows = await db.PasswordResetRequests.AsNoTracking()
            .Include(value => value.User).ThenInclude(value => value.Role).Include(value => value.User.Zone)
            .Where(value => value.Status == wanted && value.User.DeletedAt == null)
            .OrderBy(value => value.RequestedAt).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        return Ok(new { items = rows.Select(value => value.ToFrontend(now)).ToList() });
    }

    [HttpPost("{id}/reject")]
    public async Task<IActionResult> Reject(string id, CancellationToken cancellationToken)
    {
        var adminId = Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
        var now = clock.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var rejected = await db.PasswordResetRequests.Where(value => value.RequestCode == id && value.Status == PasswordResetRequestStatus.Open)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(value => value.Status, PasswordResetRequestStatus.Rejected)
                .SetProperty(value => value.ProcessedAt, now)
                .SetProperty(value => value.ProcessedByUserId, adminId), cancellationToken);
        if (rejected == 0) return FrontendProblems.ResetRequestNotOpen.ToResult();
        db.ActivityLogs.Add(new ActivityLog { UserId = adminId, Timestamp = now, Action = "PASSWORD_RESET_REQUEST_REJECTED", TargetObject = $"PasswordResetRequest:{id}" });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await realtime.PublishResetRequestsChangedAsync();
        return Ok(new { ok = true });
    }
}
