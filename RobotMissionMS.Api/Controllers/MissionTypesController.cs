using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Business.Features.MissionTypes.DTOs;
using RobotMissionMS.Business.Features.MissionTypes.Services;
using RobotMissionMS.Api.Contracts;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/mission-types")]
[Authorize]
public sealed class MissionTypesController(IMissionTypeService missionTypeService) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendMissionTypesResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<FrontendMissionTypesResponse>> GetMissionTypes(CancellationToken cancellationToken) =>
        Ok((await missionTypeService.GetMissionTypesAsync(cancellationToken)).ToFrontendMissionTypes());

    [HttpPut("{type}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<ActionResult<MissionTypeResponse>> UpdateMissionType(string type, [FromBody] UpdateMissionTypeRequest request,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId)) return Unauthorized();
        var result = await missionTypeService.UpdateAsync(userId, type, request, cancellationToken);
        if (result.IsSuccess) return Ok(result.Response);
        return result.Error switch
        {
            UpdateMissionTypeError.InvalidRequest => Problem(type: "MISSION_TYPES_INVALID_REQUEST", title: "The mission type request is invalid.", statusCode: 400),
            UpdateMissionTypeError.NotFound => Problem(type: "MISSION_TYPES_NOT_FOUND", title: "The mission type was not found.", statusCode: 404),
            UpdateMissionTypeError.PickupLocationNotFound => Problem(type: "MISSION_TYPES_PICKUP_LOCATION_NOT_FOUND", title: "A pickup location is missing, inactive, or does not belong to its floor.", statusCode: 400),
            _ => throw new InvalidOperationException("Mission type service returned an invalid update result.")
        };
    }

    [HttpPatch("{type}/status")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<ActionResult<MissionTypeResponse>> UpdateStatus(string type,
        [FromBody] UpdateMissionTypeStatusRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId)) return Unauthorized();
        var result = await missionTypeService.UpdateStatusAsync(userId, type, request, cancellationToken);
        if (result.IsSuccess) return Ok(result.Response);
        return result.Error switch
        {
            UpdateMissionTypeStatusError.InvalidRequest => Problem(type: "MISSION_TYPES_INVALID_STATUS_REQUEST", title: "The mission type status request is invalid.", statusCode: 400),
            UpdateMissionTypeStatusError.NotFound => Problem(type: "MISSION_TYPES_NOT_FOUND", title: "The mission type was not found.", statusCode: 404),
            UpdateMissionTypeStatusError.ActiveWorkExists => Problem(type: "MISSION_TYPES_ACTIVE_WORK_EXISTS", title: "The mission type has active missions or schedules.", statusCode: 409),
            _ => throw new InvalidOperationException("Mission type service returned an invalid status result.")
        };
    }
}
