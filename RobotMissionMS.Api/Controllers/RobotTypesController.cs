using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Api.Contracts;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/robot-types")]
[Authorize]
public sealed class RobotTypesController(IRobotTypeService robotTypeService) : ControllerBase
{
    /// <summary>
    /// Returns all robot types (SC-05, SC-06).
    /// Accessible by every authenticated role: Operator, Supervisor, Administrator.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(FrontendRobotTypesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<FrontendRobotTypesResponse>> GetRobotTypes(
        CancellationToken cancellationToken)
    {
        var result = await robotTypeService.GetAllAsync(cancellationToken);
        return Ok(result.ToFrontendRobotTypes());
    }

    /// <summary>
    /// Updates a robot type's editable fields (SC-05).
    /// Only Admin may call this endpoint.
    /// TypeCode is immutable and used only as a route key.
    /// </summary>
    [HttpPut("{type}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(typeof(RobotTypeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RobotTypeResponse>> UpdateRobotType(
        string type,
        [FromBody] UpdateRobotTypeRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var result = await robotTypeService.UpdateAsync(actorUserId, type, request, cancellationToken);
        if (result.IsSuccess)
            return Ok(result.Response!);

        return result.Error switch
        {
            UpdateRobotTypeError.InvalidRequest => Problem(
                type: "ROBOT_TYPES_INVALID_UPDATE_REQUEST",
                title: "The robot type update request is invalid.",
                statusCode: StatusCodes.Status400BadRequest),
            UpdateRobotTypeError.NotFound => Problem(
                type: "ROBOT_TYPES_NOT_FOUND",
                title: "The requested robot type was not found.",
                statusCode: StatusCodes.Status404NotFound),
            UpdateRobotTypeError.SlotsInUse => Problem(
                type: "ROBOT_TYPES_SLOTS_IN_USE",
                title: "The slot count cannot be reduced while active work occupies a removed slot.",
                statusCode: StatusCodes.Status409Conflict),
            _ => throw new InvalidOperationException("Robot type service returned an invalid update result.")
        };
    }

    private bool TryGetActor(out Guid userId) =>
        Guid.TryParse(User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out userId);
}
