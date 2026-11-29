using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Business.Features.ActivityLogs.DTOs;
using RobotMissionMS.Business.Features.ActivityLogs.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>
/// Compatibility feed for the current React live-map screen. The canonical
/// administration API remains /logs; this endpoint preserves mock schema.
/// </summary>
[ApiController]
[Route("api/v1/events")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class EventsController(IActivityLogService activityLogs) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendEventsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<FrontendEventsResponse>> Get(CancellationToken cancellationToken)
    {
        // ActivityLog rows are not consistently zone-scoped yet. Never leak a
        // different floor's audit history to an Operator through this compact
        // live-map feed; a scoped event projection is added with telemetry.
        if (User.IsInRole("OPERATOR"))
            return Ok(new FrontendEventsResponse([]));

        var result = await activityLogs.GetAsync(new ActivityLogQuery { PageSize = 60 }, cancellationToken);
        if (!result.IsSuccess) return Problem(type: "EVENTS_UNAVAILABLE", statusCode: StatusCodes.Status503ServiceUnavailable);
        return Ok(new FrontendEventsResponse(result.Response!.Items.Select(ToEvent).ToList()));
    }

    private static FrontendEvent ToEvent(ActivityLogEntryResponse item) => new(
        item.Id.ToString(), VietnamTime(item.Timestamp).ToString("HH:mm"), Kind(item.Action), item.Message);

    private static string Kind(string action) => action.Contains("PLAN", StringComparison.OrdinalIgnoreCase) ? "draft"
        : action.Contains("FILE", StringComparison.OrdinalIgnoreCase) || action.Contains("IMPORT", StringComparison.OrdinalIgnoreCase) ? "file"
        : "info";

    private static DateTime VietnamTime(DateTime timestamp)
    {
        var zoneId = OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh";
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(zoneId));
    }
}

public sealed record FrontendEventsResponse(IReadOnlyList<FrontendEvent> Items);
public sealed record FrontendEvent(string Id, string Time, string Kind, string Text);
