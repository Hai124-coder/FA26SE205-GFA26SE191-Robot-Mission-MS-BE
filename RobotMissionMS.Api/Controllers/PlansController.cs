using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Dispatch plan of the floor (plans.js of the mock). {taskId} is the mission code, {robotId} the robot code.</summary>
[ApiController]
[Route("api/v1/plans")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class PlansController(IPlanReadService plans, IPlanCommandService commands, FrontendRobotLookup robots, RobotMissionDbContext db) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Create(CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } floor) return FrontendProblems.Unauthenticated.ToResult();
        var created = await commands.CreateDraftAsync(userId, floor, cancellationToken);
        if (!created.IsSuccess) return FrontendProblems.From(created).ToResult();
        var result = await plans.GetPlanAsync(created.PlanId!.Value, floor, cancellationToken);
        return CreatedAtAction(nameof(Get), new { code = result.Response!.PlanCode }, await ToFrontendAsync(result.Response!, cancellationToken));
    }

    [HttpPatch("current/tasks/{taskId}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Reassign(string taskId, [FromBody] PlanTaskAssignmentRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var context = await CommandContextAsync(ifMatch, cancellationToken);
        if (context.Error is not null) return context.Error;
        if (await ResolveMissionIdAsync(taskId, cancellationToken) is not { } missionId) return FrontendProblems.TaskNotFound.ToResult();
        Guid? robotId = null;
        if (request.RobotId is { } code)
        {
            robotId = await ResolveRobotIdAsync(code, cancellationToken);
            if (robotId is null) return FrontendProblems.From(PlanCommandResult.RobotFailure(PlanCommandError.RobotNotInPlan, code)).ToResult();
        }
        return await RunAsync(context, commands.ReassignTaskAsync(context.UserId, context.Floor, missionId, robotId, context.Version, cancellationToken), cancellationToken);
    }

    [HttpPatch("current/tasks/{taskId}/priority")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Priority(string taskId, [FromBody] PlanTaskPriorityRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var context = await CommandContextAsync(ifMatch, cancellationToken);
        if (context.Error is not null) return context.Error;
        if (await ResolveMissionIdAsync(taskId, cancellationToken) is not { } missionId) return FrontendProblems.TaskNotFound.ToResult();
        return await RunAsync(context, commands.ChangeTaskPriorityAsync(context.UserId, context.Floor, missionId, request.Priority ?? string.Empty, context.Version, cancellationToken), cancellationToken);
    }

    [HttpDelete("current/trips/{robotId}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> RemoveTrip(string robotId, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var context = await CommandContextAsync(ifMatch, cancellationToken);
        if (context.Error is not null) return context.Error;
        if (await ResolveRobotIdAsync(robotId, cancellationToken) is not { } resolved) return FrontendProblems.From(PlanCommandResult.Failure(PlanCommandError.TripNotFound)).ToResult();
        return await RunAsync(context, commands.RemoveTripAsync(context.UserId, context.Floor, resolved, context.Version, cancellationToken), cancellationToken);
    }

    /// <summary>Always { ok: true }, also when the floor had no draft (mock).</summary>
    [HttpDelete("current")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Discard([FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } floor) return FrontendProblems.Unauthenticated.ToResult();
        if (!TryVersion(ifMatch, out var version)) return FrontendProblems.PlanChanged.ToResult();
        var result = await commands.DiscardCurrentAsync(userId, floor, version, cancellationToken);
        return result.IsSuccess ? Ok(new { ok = true }) : FrontendProblems.From(result).ToResult();
    }

    [HttpPost("current/release")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Release([FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var context = await CommandContextAsync(ifMatch, cancellationToken);
        if (context.Error is not null) return context.Error;
        var released = await commands.ReleaseCurrentAsync(context.UserId, context.Floor, context.Version, cancellationToken);
        if (released.Error == PlanCommandError.PlanStale)
        {
            // The mock sends the new draft with the error so the screen shows it at once.
            var current = await plans.GetCurrentAsync(new PlanCurrentQuery(), context.Floor, cancellationToken);
            var plan = current.Response is { } draft ? await ToFrontendAsync(draft, cancellationToken) : null;
            return (FrontendProblems.PlanStale with { Extensions = new Dictionary<string, object?> { ["plan"] = plan } }).ToResult();
        }
        if (!released.IsSuccess) return FrontendProblems.From(released).ToResult();
        var result = await plans.GetPlanAsync(released.PlanId!.Value, context.Floor, cancellationToken);
        return result.IsSuccess ? Ok(new { batch = result.Response!.ToFrontendBatch() }) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    /// <summary>204 when the floor has no draft (Supervisor and Administrator need ?floor=).</summary>
    [HttpGet("current")]
    public async Task<ActionResult<object>> Current([FromQuery] PlanCurrentQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await plans.GetCurrentAsync(query, OperatorFloor(), cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        return result.Response is null ? NoContent() : Ok(await ToFrontendAsync(result.Response, cancellationToken));
    }

    /// <summary>Dispatch history: released plans, newest first, unless ?status= asks for others.</summary>
    [HttpGet]
    public async Task<ActionResult<object>> List([FromQuery] PlanListQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var filtered = string.IsNullOrWhiteSpace(query.Status) ? new PlanListQuery { Page = query.Page, PageSize = query.PageSize, Floor = query.Floor, Status = "RELEASED", From = query.From, To = query.To } : query;
        var result = await plans.GetPlansAsync(filtered, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontendPlanHistory()) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    /// <summary>SC-22: one plan by its code (L-…) with the missions it sent.</summary>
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
    private async Task<object> ToFrontendAsync(PlanDetailResponse plan, CancellationToken cancellationToken) => plan.ToFrontendPlan(await robots.ForFloorAsync(plan.Floor, cancellationToken));

    private async Task<ActionResult<object>> RunAsync(PlanCommandContext context, Task<PlanCommandResult> command, CancellationToken cancellationToken)
    {
        var changed = await command;
        if (!changed.IsSuccess) return FrontendProblems.From(changed).ToResult();
        var result = await plans.GetPlanAsync(changed.PlanId!.Value, context.Floor, cancellationToken);
        return result.IsSuccess ? Ok(await ToFrontendAsync(result.Response!, cancellationToken)) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    private async Task<Guid?> ResolveMissionIdAsync(string value, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(value, out var id)) return id;
        return await db.Missions.AsNoTracking().Where(mission => mission.MissionCode == value).Select(mission => (Guid?)mission.Id).SingleOrDefaultAsync(cancellationToken);
    }

    private async Task<Guid?> ResolveRobotIdAsync(string value, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(value, out var id)) return id;
        return await db.Robots.AsNoTracking().Where(robot => robot.RobotCode == value).Select(robot => (Guid?)robot.Id).SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>The version of the plan the client was looking at. No header (or *): null, any draft will do. False: a header that is no version of a plan.</summary>
    private static bool TryVersion(string? ifMatch, out PlanVersion? version)
    {
        var text = ifMatch?.Trim().Trim('"');
        version = string.IsNullOrEmpty(text) || text == "*" ? null : PlanVersion.Parse(text);
        return version is not null || string.IsNullOrEmpty(text) || text == "*";
    }

    private async Task<PlanCommandContext> CommandContextAsync(string? ifMatch, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return PlanCommandContext.Failed(FrontendProblems.OperatorFloorNotConfigured.ToResult());
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } operatorFloor)
            return PlanCommandContext.Failed(FrontendProblems.Unauthenticated.ToResult());
        if (!TryVersion(ifMatch, out var seen)) return PlanCommandContext.Failed(FrontendProblems.PlanChanged.ToResult());
        if (seen is not null) return new PlanCommandContext(userId, operatorFloor, seen, null);

        // The React client sends the version of the plan on the screen. A client without If-Match works on the current draft: a change
        // in between is still caught by the row lock and the version check in the service.
        var draft = await db.DispatchPlans.AsNoTracking().SingleOrDefaultAsync(plan => plan.Status == DispatchPlanStatus.Draft && plan.Zone.Code == operatorFloor, cancellationToken);
        return draft is not null ? new PlanCommandContext(userId, operatorFloor, PlanVersion.Of(draft), null) : PlanCommandContext.Failed(FrontendProblems.PlanNotFound.ToResult());
    }

    private sealed record PlanCommandContext(Guid UserId, string Floor, PlanVersion Version, ActionResult? Error)
    {
        public static PlanCommandContext Failed(ActionResult error) => new(Guid.Empty, string.Empty, new PlanVersion(null, 0), error);
    }
}
