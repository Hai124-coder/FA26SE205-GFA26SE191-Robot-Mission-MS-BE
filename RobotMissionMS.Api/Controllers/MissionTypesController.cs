using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Catalog.DTOs;
using RobotMissionMS.Business.Features.Catalog.Services;
using RobotMissionMS.Business.Features.MissionTypes.Services;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/mission-types")]
[Authorize]
public sealed class MissionTypesController(IMissionTypeService missionTypeService, ICatalogAdminService admin, CatalogChangeNotifier changes,
    TimeProvider clock) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendMissionTypesResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<FrontendMissionTypesResponse>> GetMissionTypes(CancellationToken cancellationToken) =>
        Ok((await missionTypeService.GetMissionTypesAsync(cancellationToken))
            .ToFrontendMissionTypes(await admin.GetMissionTypeUsageAsync(clock.GetUtcNow().UtcDateTime, cancellationToken)));

    /// <summary>saveMtype of engine.js: name, robot type, description, pickup per floor and confirm timeout. The mode never changes.</summary>
    [HttpPut("{type}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> UpdateMissionType(string type, [FromBody] SaveMissionTypeRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return await DoneAsync(await admin.UpdateMissionTypeAsync(userId, type, request, clock.GetUtcNow().UtcDateTime, cancellationToken), cancellationToken);
    }

    /// <summary>mtypeToggle of engine.js: refused while tasks of the type are not finished; its schedules stop running.</summary>
    [HttpPatch("{type}/status")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> UpdateStatus(string type, [FromBody] SetActiveRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return await DoneAsync(await admin.SetMissionTypeActiveAsync(userId, type, request.Active, clock.GetUtcNow().UtcDateTime, cancellationToken), cancellationToken);
    }

    private async Task<IActionResult> DoneAsync(CatalogWriteResult<MissionTypeSaved> result, CancellationToken cancellationToken)
    {
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        var saved = result.Response!;
        if (saved.Changed) await changes.ChangedAsync("missionTypes");
        var usage = await admin.GetMissionTypeUsageAsync(clock.GetUtcNow().UtcDateTime, cancellationToken);
        return Ok(new FrontendMissionTypeUpdated(saved.Type.ToFrontendMissionType(usage.GetValueOrDefault(saved.Type.Code)), saved.Changed, saved.Schedules));
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out userId);
}
