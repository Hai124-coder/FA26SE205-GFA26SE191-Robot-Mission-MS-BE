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
        var created = await commands.CreatePlanAsync(userId, floor, cancellationToken);
        if (!created.IsSuccess) return FrontendProblems.From(created).ToResult();
        var result = await plans.GetPlanAsync(created.PlanId!.Value, floor, cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = created.PlanId }, await ToFrontendAsync(result.Response!, cancellationToken));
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
        var result = await commands.DiscardCurrentAsync(userId, floor, Version(ifMatch), cancellationToken);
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

    /// <summary>One plan by id or by code (L-106).</summary>
    [HttpGet("{id}")]
    public async Task<ActionResult<object>> Get(string id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = Guid.TryParse(id, out var guid)
            ? await plans.GetPlanAsync(guid, OperatorFloor(), cancellationToken)
            : await plans.GetPlanByCodeAsync(id, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(await ToFrontendAsync(result.Response!, cancellationToken)) : FrontendProblems.From(result.Error!.Value).ToResult();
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

    private static long? Version(string? ifMatch) => long.TryParse(ifMatch?.Trim().Trim('"'), out var version) && version > 0 ? version : null;

    private async Task<PlanCommandContext> CommandContextAsync(string? ifMatch, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return PlanCommandContext.Failed(FrontendProblems.OperatorFloorNotConfigured.ToResult());
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } operatorFloor)
            return PlanCommandContext.Failed(FrontendProblems.Unauthenticated.ToResult());
        if (Version(ifMatch) is { } headerVersion) return new PlanCommandContext(userId, operatorFloor, headerVersion, null);

        // The React client sends no If-Match: the version of the current draft is used, so a change by another
        // Operator in between is still caught by the row lock and the version check in the service.
        var version = await db.DispatchPlans.AsNoTracking().Where(plan => plan.Status == DispatchPlanStatus.Draft && plan.Zone.Code == operatorFloor)
            .Select(plan => (long?)plan.Version).SingleOrDefaultAsync(cancellationToken);
        return version is { } current ? new PlanCommandContext(userId, operatorFloor, current, null) : PlanCommandContext.Failed(FrontendProblems.PlanNotFound.ToResult());
    }

    private sealed record PlanCommandContext(Guid UserId, string Floor, long Version, ActionResult? Error)
    {
        public static PlanCommandContext Failed(ActionResult error) => new(Guid.Empty, string.Empty, 0, error);
    }
}
