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
[Route("api/v1/floors")]
[Authorize]
public sealed class FloorsController(IFloorService floorService, ILocationService locationService, MapChangeNotifier changes) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendFloorsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<FrontendFloorsResponse>> GetFloors([FromQuery] FloorListQuery query, CancellationToken cancellationToken)
    {
        var result = await floorService.GetFloorsAsync(query, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.Validation.ToResult();
        var floors = result.Response!.Items.Where(floor => !IsOtherFloor(floor.Code)).ToList();
        return Ok(floors.ToFrontendFloors(User.IsInRole("ADMIN")));
    }

    [HttpGet("{floorCode}/map")]
    [ProducesResponseType(typeof(FrontendMapResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FrontendMapResponse>> GetPublishedMap(string floorCode, CancellationToken cancellationToken)
    {
        if (IsOtherFloor(floorCode)) return FrontendProblems.FloorNotFound.ToResult();
        var result = await floorService.GetPublishedMapAsync(floorCode, cancellationToken);
        if (result.IsSuccess)
        {
            var map = result.Response!;
            var locations = await locationService.GetLocationsAsync(new LocationListQuery { Floor = map.FloorCode }, null, cancellationToken);
            return locations.IsSuccess ? Ok(map.ToFrontendMap(locations.Response!.Items)) : FrontendProblems.Validation.ToResult();
        }

        return result.Error switch
        {
            FloorMapError.FloorNotFound => FrontendProblems.FloorNotFound.ToResult(),
            FloorMapError.MapNotPublished => FrontendProblems.MapNotPublished.ToResult(),
            _ => throw new InvalidOperationException("Floor service returned an invalid map result.")
        };
    }

    /// <summary>A floor, empty or copied from another floor with its published map and its locations (copyFrom).</summary>
    [HttpPost]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(typeof(FrontendFloorCreated), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendFloorCreated>> CreateFloor([FromBody] CreateFloorRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await floorService.CreateFloorAsync(userId, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        var created = result.Response!;
        await changes.ChangedAsync(created.Floor.Code);
        return StatusCode(StatusCodes.Status201Created, new FrontendFloorCreated(created.Floor.ToFrontendFloor(true), created.CopiedLocations));
    }

    /// <summary>Name, description and background picture (a data URL, "" to remove it).</summary>
    [HttpPut("{floorCode}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(typeof(FrontendFloorUpdated), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [RequestSizeLimit(4 * 1024 * 1024)]
    public async Task<ActionResult<FrontendFloorUpdated>> UpdateFloor(string floorCode, [FromBody] UpdateFloorRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await floorService.UpdateFloorAsync(userId, floorCode, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        var updated = result.Response!;
        if (updated.Changed) await changes.ChangedAsync(updated.Floor.Code);
        return Ok(new FrontendFloorUpdated(updated.Floor.ToFrontendFloor(true), updated.Changed));
    }

    /// <summary>Blocked by its robots, its open missions, or when it is the last floor (FLOOR_IN_USE with references).</summary>
    [HttpDelete("{floorCode}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteFloor(string floorCode, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await floorService.DeleteFloorAsync(userId, floorCode, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(result.Response!.Code);
        return NoContent();
    }

    // An Operator only knows the floor assigned to the account.
    private bool IsOtherFloor(string floorCode) => User.IsInRole("OPERATOR") && User.FindFirstValue("rmms:floor") != floorCode;
    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out userId);
}
