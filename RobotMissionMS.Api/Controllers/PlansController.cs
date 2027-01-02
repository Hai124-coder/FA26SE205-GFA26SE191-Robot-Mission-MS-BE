using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Dispatch history: one entry (L-…) per robot that left. What happens next is /dispatch.</summary>
[ApiController]
[Route("api/v1/plans")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class PlansController(IPlanReadService plans) : ControllerBase
{
    /// <summary>Newest first; only what left, unless ?status= asks for others.</summary>
    [HttpGet]
    public async Task<ActionResult<object>> List([FromQuery] PlanListQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var filtered = string.IsNullOrWhiteSpace(query.Status) ? new PlanListQuery { Page = query.Page, PageSize = query.PageSize, Floor = query.Floor, Status = "RELEASED", From = query.From, To = query.To } : query;
        var result = await plans.GetPlansAsync(filtered, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontendPlanHistory()) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    /// <summary>SC-22: one entry by its code (L-…) with the missions it sent.</summary>
    [HttpGet("{code}")]
    public async Task<ActionResult<object>> Get(string code, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await plans.GetBatchAsync(code, OperatorFloor(), cancellationToken);
        if (result.Error == PlanReadError.NotFound) return FrontendProblems.BatchNotFound.ToResult();
        return result.IsSuccess ? Ok(result.Response!.ToFrontend()) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    private string? OperatorFloor() => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
    private bool OperatorWithoutFloor() => User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(OperatorFloor());
}
