using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.ChargingSessions.DTOs;
using RobotMissionMS.Business.Features.ChargingSessions.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Charging history of SC-18 and SC-14: robot by code (robotId=MED-01), station by code or name, from and to as dates.</summary>
[ApiController]
[Route("api/v1/charging-sessions")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class ChargingSessionsController(IChargingSessionService sessions) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] ChargingSessionListQuery query, CancellationToken cancellationToken)
    {
        var floor = User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
        if (User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(floor)) return FrontendProblems.OperatorFloorNotConfigured.ToResult();

        var result = await sessions.ListAsync(query, floor, cancellationToken);
        if (!result.IsSuccess) return new FrontendProblem(400, "CHARGING_SESSIONS_INVALID_QUERY", "Điều kiện lọc phiên sạc không hợp lệ").ToResult();
        var page = result.Response!;
        return Ok(new FrontendChargingSessionsResponse(page.Items.Select(session => session.ToFrontendChargingSession()).ToList(), page.Page, page.PageSize, page.Total));
    }
}
