using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Controllers;

/// <summary>SC-11: what leaves next on a floor and what waits. Robots leave by themselves; the Operator steps in here. {robotId} and {taskId} are codes (MED-01, NV-…).</summary>
[ApiController]
[Route("api/v1/dispatch")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class DispatchController(IDispatchReadService reads, IDispatchService dispatch, FrontendRobotLookup robots, RobotMissionDbContext db, TimeProvider clock) : ControllerBase
{
    /// <summary>204 without a floor (Supervisor and Administrator need ?floor=).</summary>
    [HttpGet]
    public async Task<ActionResult<object>> Get([FromQuery] string? floor, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        return (OperatorFloor() ?? floor?.Trim()) is { Length: > 0 and <= 50 } code ? await BoardAsync(code, cancellationToken) : NoContent();
    }

    [HttpPost("pause")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<ActionResult<object>> Pause(CancellationToken cancellationToken) => RunAsync((user, floor) => dispatch.SetPausedAsync(user, floor, true, cancellationToken), cancellationToken);

    [HttpPost("resume")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<ActionResult<object>> Resume(CancellationToken cancellationToken) => RunAsync((user, floor) => dispatch.SetPausedAsync(user, floor, false, cancellationToken), cancellationToken);

    /// <summary>The robot leaves now with the missions the Operator sees. 409 DISPATCH_CHANGED when the list is another one by now.</summary>
    [HttpPost("robots/{robotId}/go")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Go(string robotId, [FromBody] DispatchGoRequest request, CancellationToken cancellationToken)
    {
        var codes = (request.TaskIds ?? []).Distinct().ToList();
        var robot = await db.Robots.AsNoTracking().Where(value => value.RobotCode == robotId).Select(value => (Guid?)value.Id).SingleOrDefaultAsync(cancellationToken);
        var missions = await db.Missions.AsNoTracking().Where(mission => codes.Contains(mission.MissionCode)).Select(mission => mission.Id).ToListAsync(cancellationToken);
        return await RunAsync((user, floor) => robot is not { } id ? Task.FromResult<DispatchError?>(DispatchError.RobotNotOfFloor)
            : missions.Count == 0 || missions.Count != codes.Count ? Task.FromResult<DispatchError?>(DispatchError.TripChanged)
            : dispatch.SendAsync(user, floor, id, missions, cancellationToken), cancellationToken);
    }

    /// <summary>{ robotId } gives the mission to a robot, { hold: true } keeps it in the queue, neither leaves the choice to the system.</summary>
    [HttpPatch("tasks/{taskId}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<object>> Arrange(string taskId, [FromBody] DispatchArrangeRequest request, CancellationToken cancellationToken)
    {
        var mission = await db.Missions.AsNoTracking().Where(value => value.MissionCode == taskId).Select(value => (Guid?)value.Id).SingleOrDefaultAsync(cancellationToken);
        if (mission is not { } missionId) return FrontendProblems.TaskNotFound.ToResult();
        Guid? robotId = null;
        if (!string.IsNullOrWhiteSpace(request.RobotId))
        {
            robotId = await db.Robots.AsNoTracking().Where(value => value.RobotCode == request.RobotId).Select(value => (Guid?)value.Id).SingleOrDefaultAsync(cancellationToken);
            if (robotId is null) return FrontendProblems.From(DispatchError.RobotNotOfFloor).ToResult();
        }
        return await RunAsync((user, floor) => dispatch.ArrangeAsync(user, floor, missionId, robotId, request.Hold, cancellationToken), cancellationToken);
    }

    private async Task<ActionResult<object>> RunAsync(Func<Guid, string, Task<DispatchError?>> command, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } floor) return FrontendProblems.Unauthenticated.ToResult();
        return await command(userId, floor) is { } error ? FrontendProblems.From(error).ToResult() : await BoardAsync(floor, cancellationToken);
    }

    private async Task<ActionResult<object>> BoardAsync(string floor, CancellationToken cancellationToken) =>
        await reads.GetAsync(floor, cancellationToken) is { } board ? Ok(board.ToFrontend(await robots.ForFloorAsync(floor, cancellationToken), clock.GetUtcNow().UtcDateTime))
            : FrontendProblems.FloorNotFound.ToResult();

    private string? OperatorFloor() => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
    private bool OperatorWithoutFloor() => User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(OperatorFloor());
}

public sealed record DispatchGoRequest(IReadOnlyList<string>? TaskIds);
public sealed record DispatchArrangeRequest(string? RobotId, bool Hold = false);
