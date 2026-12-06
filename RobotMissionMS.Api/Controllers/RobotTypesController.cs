using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/robot-types")]
[Authorize]
public sealed class RobotTypesController(IRobotTypeService robotTypeService, IRobotAdminService admin, RobotChangeNotifier changes) : ControllerBase
{
    /// <summary>RTYPE of engine.js with the number of robots of each type (SC-05, SC-06).</summary>
    [HttpGet]
    public async Task<ActionResult<FrontendRobotTypesResponse>> GetRobotTypes(CancellationToken cancellationToken)
    {
        var result = await robotTypeService.GetAllAsync(cancellationToken);
        return Ok(result.ToFrontendRobotTypes(await admin.CountByTypeAsync(cancellationToken)));
    }

    /// <summary>saveRtype of engine.js: slots × load per slot ≤ payload, and every item fits the load per slot. The type code never changes.</summary>
    [HttpPut("{type}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> UpdateRobotType(string type, [FromBody] SaveRobotTypeRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var actorUserId)) return Unauthorized();
        var result = await admin.UpdateTypeAsync(actorUserId, type, request, DateTime.UtcNow, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        var counts = await admin.CountByTypeAsync(cancellationToken);
        if (result.Response!.Changed) await changes.ChangedAsync(null, null);
        return Ok(new FrontendRobotTypeUpdated(result.Response.Type.ToFrontendRobotType(counts.GetValueOrDefault(type)), result.Response.Changed));
    }
}
