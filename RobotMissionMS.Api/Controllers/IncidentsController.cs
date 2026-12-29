using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>SC-16 Cảnh báo &amp; sự cố, same paths and shapes as the mock (handlers/incidents.js). The id is the code SC-….</summary>
[ApiController]
[Route("api/v1/incidents")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class IncidentsController(IIncidentCommandService commands, IIncidentReadService incidents, RobotLiveStore live, TimeProvider clock) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
    private string? OperatorFloor => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
    private bool OperatorWithoutFloor => User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(OperatorFloor);

    /// <summary>filter: open (default), ROBOT, MISSION, SYSTEM, all. Comes with the counts of every tab and the statistics.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? filter, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        return Ok((await incidents.GetIncidentsAsync(filter, OperatorFloor, cancellationToken)).ToFrontend(clock.GetUtcNow().UtcDateTime));
    }

    [HttpGet("stats")]
    public async Task<IActionResult> Stats(CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        return Ok((await incidents.GetStatsAsync(OperatorFloor, cancellationToken)).ToFrontend());
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var detail = await DetailAsync(id, cancellationToken);
        return detail is null ? FrontendProblems.IncidentNotFound.ToResult() : Ok(detail);
    }

    /// <summary>One button of the Operator: { action, assignee?, after?, robotId?, reason? }. Returns { incident, messages }.</summary>
    [HttpPost("{id}/actions")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> ApplyAction(string id, [FromBody] ApplyIncidentActionRequest request, CancellationToken cancellationToken)
    {
        if (OperatorFloor is not { Length: > 0 } floor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await commands.ApplyActionAsync(id, ActorId, floor, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        return Ok(new { incident = await DetailAsync(id, cancellationToken), messages = result.Messages.Select(item => new { message = item.Message, kind = item.Kind }).ToList() });
    }

    private async Task<object?> DetailAsync(string code, CancellationToken cancellationToken)
    {
        var result = await incidents.GetIncidentAsync(code, OperatorFloor, ActorId, cancellationToken);
        if (!result.IsSuccess) return null;
        var detail = result.Response!;
        return detail.ToFrontend(detail.RobotCode is { } robot ? live.Find(robot) : null, clock.GetUtcNow().UtcDateTime);
    }
}
