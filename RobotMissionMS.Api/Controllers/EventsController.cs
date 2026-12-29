using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Operation feed of the live map. An Operator only sees the floor assigned to the account.</summary>
[ApiController]
[Route("api/v1/events")]
[Authorize]
public sealed class EventsController(IActivityLogService activityLogs, TimeProvider clock) : ControllerBase
{
    private static readonly string[] Kinds = ["info", "ok", "warn", "crit", "draft", "file"];

    [HttpGet]
    public async Task<ActionResult<FrontendEventsResponse>> Get([FromQuery] DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var floor = User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
        if (User.IsInRole("OPERATOR") && floor is null) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var items = await activityLogs.GetEventsAsync(floor, since?.UtcDateTime, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        return Ok(new FrontendEventsResponse(items.Select(item => new FrontendEvent(item.Id, VietnamTime.When(item.Timestamp, now),
            Kinds.Contains(item.Kind) ? item.Kind! : "info", item.Text)).ToList()));
    }
}

public sealed record FrontendEventsResponse(IReadOnlyList<FrontendEvent> Items);
public sealed record FrontendEvent(long Id, string Time, string Kind, string Text);
