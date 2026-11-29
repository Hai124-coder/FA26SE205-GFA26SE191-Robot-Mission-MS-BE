using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/plans")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class PlansController(IPlanReadService plans, IPlanCommandService commands, RobotMissionDbContext db) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Create(CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } floor) return Unauthorized();
        var created = await commands.CreateFallbackAsync(userId, floor, cancellationToken);
        if (!created.IsSuccess) return CommandFailure(created.Error!.Value);
        var result = await plans.GetPlanAsync(created.PlanId!.Value, floor, cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = created.PlanId }, result.Response!.ToFrontendPlan());
    }
    [HttpPatch("current/tasks/{taskId}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Reassign(string taskId, [FromBody] PlanTaskAssignmentRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var missionId = await ResolveMissionIdAsync(taskId, cancellationToken);
        if (missionId is null) return Problem(type: "PLAN_TASK_NOT_FOUND", statusCode: 404);
        var robotId = await ResolveRobotIdAsync(request.RobotId, cancellationToken);
        if (request.RobotId is not null && robotId is null) return Problem(type: "PLAN_ROBOT_NOT_FOUND", statusCode: 404);
        return await Modify(ifMatch, (userId, floor, version) => commands.ReassignTaskAsync(userId, floor, missionId.Value, robotId, version, cancellationToken));
    }

    [HttpPatch("current/tasks/{taskId}/priority")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Priority(string taskId, [FromBody] PlanTaskPriorityRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var missionId = await ResolveMissionIdAsync(taskId, cancellationToken);
        if (missionId is null) return Problem(type: "PLAN_TASK_NOT_FOUND", statusCode: 404);
        return await Modify(ifMatch, (userId, floor, version) => commands.ChangeTaskPriorityAsync(userId, floor, missionId.Value, request.Priority ?? string.Empty, version, cancellationToken));
    }

    [HttpDelete("current/trips/{robotId}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> RemoveTrip(string robotId, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var resolvedRobotId = await ResolveRobotIdAsync(robotId, cancellationToken);
        if (resolvedRobotId is null) return Problem(type: "PLAN_ROBOT_NOT_FOUND", statusCode: 404);
        return await Modify(ifMatch, (userId, floor, version) => commands.RemoveTripAsync(userId, floor, resolvedRobotId.Value, version, cancellationToken));
    }

    [HttpDelete("current")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> Discard([FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var context = await CommandContextAsync(ifMatch, cancellationToken);
        if (context.Error is not null) return context.Error;
        var result = await commands.DiscardCurrentAsync(context.UserId, context.Floor, context.Version, cancellationToken);
        return result.IsSuccess ? NoContent() : CommandFailure(result.Error!.Value);
    }
    [HttpPost("current/release")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Release([FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var context = await CommandContextAsync(ifMatch, cancellationToken);
        if (context.Error is not null) return context.Error;
        var changed = await commands.ReleaseCurrentAsync(context.UserId, context.Floor, context.Version, cancellationToken);
        if (!changed.IsSuccess) return CommandFailure(changed.Error!.Value);
        var plan = await plans.GetPlanAsync(changed.PlanId!.Value, context.Floor, cancellationToken);
        if (!plan.IsSuccess) return Failure(plan.Error!.Value);
        return Ok(new
        {
            batch = new
            {
                id = plan.Response!.Id.ToString("D"), time = plan.Response.CreatedAt.ToLocalTime().ToString("HH:mm"),
                by = string.Empty, source = plan.Response.Source, adjust = plan.Response.ManualEditCount,
                trips = plan.Response.TripCount, tasks = plan.Response.AssignedTaskCount,
                distance = Math.Round(plan.Response.EstimatedDistanceM ?? 0), baseDistance = Math.Round(plan.Response.BaselineDistanceM ?? 0),
                result = plan.Response.Status
            }
        });
    }
    [HttpGet("current")]
    public async Task<ActionResult<object>> Current([FromQuery] PlanCurrentQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        var result = await plans.GetCurrentAsync(query, OperatorFloor(), cancellationToken);
        if (!result.IsSuccess) return Failure(result.Error!.Value);
        return result.Response is null ? NoContent() : Ok(result.Response.ToFrontendPlan());
    }

    [HttpGet]
    public async Task<ActionResult<object>> List([FromQuery] PlanListQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        var result = await plans.GetPlansAsync(query, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontendPlanHistory()) : Failure(result.Error!.Value);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<object>> Get(Guid id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        var result = await plans.GetPlanAsync(id, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontendPlan()) : Failure(result.Error!.Value);
    }

    private string? OperatorFloor() => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
    private bool OperatorWithoutFloor() => User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(OperatorFloor());
    private async Task<ActionResult<object>> Modify(string? ifMatch, Func<Guid, string, long, Task<PlanCommandResult>> action)
    {
        var context = await CommandContextAsync(ifMatch, HttpContext.RequestAborted);
        if (context.Error is not null) return context.Error;
        var changed = await action(context.UserId, context.Floor, context.Version);
        if (!changed.IsSuccess) return CommandFailure(changed.Error!.Value);
        var result = await plans.GetPlanAsync(changed.PlanId!.Value, context.Floor);
        return result.IsSuccess ? Ok(result.Response!.ToFrontendPlan()) : Failure(result.Error!.Value);
    }
    private async Task<Guid?> ResolveMissionIdAsync(string value, CancellationToken cancellationToken)
    {
        if (Guid.TryParse(value, out var id)) return id;
        return await db.Missions.AsNoTracking().Where(mission => mission.MissionCode == value).Select(mission => (Guid?)mission.Id).SingleOrDefaultAsync(cancellationToken);
    }
    private async Task<Guid?> ResolveRobotIdAsync(string? value, CancellationToken cancellationToken)
    {
        if (value is null) return null;
        if (Guid.TryParse(value, out var id)) return id;
        return await db.Robots.AsNoTracking().Where(robot => robot.RobotCode == value).Select(robot => (Guid?)robot.Id).SingleOrDefaultAsync(cancellationToken);
    }
    private async Task<PlanCommandContext> CommandContextAsync(string? ifMatch, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return PlanCommandContext.Failed(Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409));
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } operatorFloor)
            return PlanCommandContext.Failed(Unauthorized());
        if (long.TryParse(ifMatch?.Trim().Trim('"'), out var headerVersion) && headerVersion > 0)
            return new PlanCommandContext(userId, operatorFloor, headerVersion, null);

        // The existing React client has no If-Match support. Resolve its current
        // draft version server-side while retaining optimistic concurrency for
        // clients that do provide the header.
        var current = await plans.GetCurrentAsync(new PlanCurrentQuery(), operatorFloor, cancellationToken);
        if (!current.IsSuccess || current.Response is null)
            return PlanCommandContext.Failed(Problem(type: "PLAN_DRAFT_NOT_FOUND", statusCode: 404));
        return new PlanCommandContext(userId, operatorFloor, current.Response.Version, null);
    }
    private sealed record PlanCommandContext(Guid UserId, string Floor, long Version, ActionResult? Error)
    {
        public static PlanCommandContext Failed(ActionResult error) => new(Guid.Empty, string.Empty, 0, error);
    }
    private static ActionResult Failure(PlanReadError error) => error switch
    {
        PlanReadError.InvalidQuery => new ObjectResult(new ProblemDetails { Type = "PLANS_INVALID_QUERY", Status = 400 }) { StatusCode = 400 },
        PlanReadError.NotFound => new ObjectResult(new ProblemDetails { Type = "PLAN_NOT_FOUND", Status = 404 }) { StatusCode = 404 },
        PlanReadError.FloorForbidden => new ObjectResult(new ProblemDetails { Type = "FLOOR_FORBIDDEN", Status = 403 }) { StatusCode = 403 },
        _ => throw new InvalidOperationException("Plan service returned an invalid read result.")
    };
    private static ActionResult CommandFailure(PlanCommandError error) => error switch
    {
        PlanCommandError.InvalidRequest => new ObjectResult(new ProblemDetails { Type = "PLANS_INVALID_REQUEST", Status = 400 }) { StatusCode = 400 },
        PlanCommandError.FloorNotFound => new ObjectResult(new ProblemDetails { Type = "FLOOR_NOT_FOUND", Status = 404 }) { StatusCode = 404 },
        PlanCommandError.FloorInactive => new ObjectResult(new ProblemDetails { Type = "FLOOR_INACTIVE", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.QueueConfigurationInvalid => new ObjectResult(new ProblemDetails { Type = "PLAN_QUEUE_CONFIGURATION_INVALID", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.NoCurrentPlan => new ObjectResult(new ProblemDetails { Type = "PLAN_DRAFT_NOT_FOUND", Status = 404 }) { StatusCode = 404 },
        PlanCommandError.TaskNotFound => new ObjectResult(new ProblemDetails { Type = "PLAN_TASK_NOT_FOUND", Status = 404 }) { StatusCode = 404 },
        PlanCommandError.FloorForbidden => new ObjectResult(new ProblemDetails { Type = "FLOOR_FORBIDDEN", Status = 403 }) { StatusCode = 403 },
        PlanCommandError.WrongRobotType => new ObjectResult(new ProblemDetails { Type = "BR-13_WRONG_TYPE", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.PickupMismatch => new ObjectResult(new ProblemDetails { Type = "BR-10_PICKUP_MISMATCH", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.SlotFull => new ObjectResult(new ProblemDetails { Type = "BR-11_SLOT_FULL", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.RobotUnavailable => new ObjectResult(new ProblemDetails { Type = "PLAN_ROBOT_UNAVAILABLE", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.MapNotPublished => new ObjectResult(new ProblemDetails { Type = "PLAN_MAP_NOT_PUBLISHED", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.VersionConflict => new ObjectResult(new ProblemDetails { Type = "PLAN_VERSION_CONFLICT", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.PlanStale => new ObjectResult(new ProblemDetails { Type = "PLAN_STALE", Status = 409 }) { StatusCode = 409 },
        PlanCommandError.NoAssignedTasks => new ObjectResult(new ProblemDetails { Type = "PLAN_HAS_NO_ASSIGNED_TASKS", Status = 409 }) { StatusCode = 409 },
        _ => throw new InvalidOperationException("Plan command service returned an invalid result.")
    };
}
