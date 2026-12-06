using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.Reports.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>SC-20 Tổng quan of the Supervisor: the day of the whole hospital.</summary>
[ApiController]
[Route("api/v1/dashboard")]
[Authorize(Policy = AuthPolicies.SupervisorOnly)]
public sealed class DashboardController(ISupervisorReportService reports, FrontendRobotLookup robots, TimeProvider clock) : ControllerBase
{
    [HttpGet("overview")]
    [ProducesResponseType(typeof(FrontendDashboard), StatusCodes.Status200OK)]
    public async Task<ActionResult<FrontendDashboard>> Overview(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return Ok((await reports.GetDashboardAsync(now, cancellationToken)).ToFrontend(robots.LowBatteryPercent, now));
    }
}
