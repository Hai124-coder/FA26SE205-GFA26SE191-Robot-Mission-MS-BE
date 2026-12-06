using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Floors.DTOs;
using RobotMissionMS.Business.Features.Floors.Services;
using RobotMissionMS.Business.Features.Locations.DTOs;
using RobotMissionMS.Business.Features.Locations.Services;
using RobotMissionMS.Api.Contracts;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/locations")]
[Authorize]
public sealed class LocationsController(ILocationService locationService, IFloorService floorService, MapChangeNotifier changes) : ControllerBase
{
    /// <summary>The Administrator also gets usedBy (locUse() of engine.js) and the robots charging at each station.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(FrontendLocationsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<FrontendLocationsResponse>> GetLocations([FromQuery] LocationListQuery query,
        CancellationToken cancellationToken)
    {
        var operatorFloor = User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
        if (User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(operatorFloor))
            return FrontendProblems.OperatorFloorNotConfigured.ToResult();

        var result = await locationService.GetLocationsAsync(query, operatorFloor, cancellationToken, User.IsInRole("ADMIN"));
        if (!result.IsSuccess) return FrontendProblems.Validation.ToResult();
        var locations = result.Response!.Items.Where(location => string.IsNullOrWhiteSpace(query.Floor) || location.Floor == query.Floor).ToList();
        return Ok(new FrontendLocationsResponse(await ToFrontendAsync(locations, cancellationToken)));
    }

    /// <summary>x, y are where the Administrator clicked on the floor plan (pixels of the 1000 × 440 view); the location takes the nearest free stop.</summary>
    [HttpPost]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(typeof(FrontendLocation), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendLocation>> CreateLocation([FromBody] FrontendLocationSave request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (!request.InView) return FrontendProblems.CoordinatesOutOfMap.ToResult();
        var result = await locationService.CreateLocationAsync(userId, request.ToCreateRequest(), cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(result.Response!.Floor);
        return StatusCode(StatusCodes.Status201Created, (await ToFrontendAsync([result.Response!], cancellationToken))[0]);
    }

    [HttpPut("{code}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(typeof(FrontendLocationUpdated), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendLocationUpdated>> UpdateLocation(string code, [FromBody] FrontendLocationSave request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (!request.InView) return FrontendProblems.CoordinatesOutOfMap.ToResult();
        var result = await locationService.UpdateLocationAsync(userId, code, request.ToUpdateRequest(), cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result, request.Ports).ToResult();
        var updated = result.Response!;
        if (updated.Changed) await changes.ChangedAsync(updated.Location.Floor);
        return Ok(new FrontendLocationUpdated((await ToFrontendAsync([updated.Location], cancellationToken))[0], updated.Changed));
    }

    [HttpPatch("{code}/status")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(typeof(FrontendLocation), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendLocation>> UpdateLocationStatus(string code, [FromBody] UpdateLocationStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await locationService.UpdateLocationStatusAsync(userId, code, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(result.Response!.Floor);
        return Ok(result.Response!.IsActive ? (await ToFrontendAsync([result.Response!], cancellationToken))[0] : null);
    }

    /// <summary>locDelDo() of engine.js: refused with LOCATION_IN_USE and the reasons of locBlockers() in references.</summary>
    [HttpDelete("{code}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteLocation(string code, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await locationService.DeleteLocationAsync(userId, code, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(result.Response!.Floor);
        return NoContent();
    }

    private async Task<IReadOnlyList<FrontendLocation>> ToFrontendAsync(IReadOnlyList<LocationResponse> locations, CancellationToken cancellationToken)
    {
        var maps = new List<FloorMapResponse>();
        foreach (var floor in locations.Select(location => location.Floor).Distinct())
            if (await floorService.GetPublishedMapAsync(floor, cancellationToken) is { IsSuccess: true } map) maps.Add(map.Response!);
        return locations.ToFrontendLocations(maps);
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out userId);
}
