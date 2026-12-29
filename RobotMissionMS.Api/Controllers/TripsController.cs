using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/trips")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class TripsController(IPlanReadService plans, FrontendRobotLookup robots, TimeProvider clock) : ControllerBase
{
    /// <summary>Trips screen (trips.js of the mock): running trips and the last 50 finished. Filters: status, kind, robotId (code), floor.</summary>
    [HttpGet]
    public async Task<ActionResult<object>> List([FromQuery] TripListQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var floor = OperatorFloor() ?? (string.IsNullOrWhiteSpace(query.Floor) ? null : query.Floor.Trim());
        var result = await plans.GetTripBoardAsync(query, OperatorFloor(), cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        return Ok(result.Response!.ToFrontendTrips(await robots.ForFloorAsync(floor, cancellationToken), robots.LowBatteryPercent, clock.GetUtcNow().UtcDateTime));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<TripDetailResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await plans.GetTripAsync(id, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    private string? OperatorFloor() => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
    private bool OperatorWithoutFloor() => User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(OperatorFloor());
}
