using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.ChargingStations.DTOs;
using RobotMissionMS.Business.Features.ChargingStations.Services;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/charging-stations")]
[Authorize]
public sealed class ChargingStationsController(IChargingStationService chargingStationService, MapChangeNotifier changes) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendChargingStationsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendChargingStationsResponse>> GetChargingStations([FromQuery] ChargingStationListQuery query,
        CancellationToken cancellationToken)
    {
        var operatorFloor = User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
        if (User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(operatorFloor))
            return FrontendProblems.OperatorFloorNotConfigured.ToResult();

        var result = await chargingStationService.GetChargingStationsAsync(query, operatorFloor, cancellationToken);
        return result.IsSuccess
            ? Ok(new FrontendChargingStationsResponse(result.Response!.Items.Select(station => station.ToFrontendChargingStation()).ToList()))
            : FrontendProblems.Validation.ToResult();
    }

    /// <summary>Number of ports, 1 to 8 and not below the robots charging there now.</summary>
    [HttpPatch("{code}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(typeof(FrontendChargingStation), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendChargingStation>> UpdateChargingStation(string code,
        [FromBody] UpdateChargingStationRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId)) return Unauthorized();
        var result = await chargingStationService.UpdateChargingStationAsync(userId, code, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result, request.Capacity).ToResult();
        await changes.ChangedAsync(result.Response!.Floor);
        return Ok(result.Response!.ToFrontendChargingStation());
    }
}
