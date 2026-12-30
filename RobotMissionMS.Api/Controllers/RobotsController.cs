using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Configuration.Services;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Robots by public code (MED-01): SC-05 for the Administrator, SC-14 for Operator and Supervisor (docs/02 section 4).</summary>
[ApiController]
[Route("api/v1/robots")]
[Authorize]
public sealed class RobotsController(
    IRobotService robotService,
    IRobotAdminService admin,
    RobotLiveStore live,
    RobotLiveCatalog liveCatalog,
    IChargingSessionService chargingSessions,
    IRobotControlCommandService controlCommands,
    RobotCommandOutboxSignal outbox,
    IIncidentReadService incidents,
    IPlanReadService plans,
    IConfigurationService configuration,
    RobotChangeNotifier changes) : ControllerBase
{
    /// <summary>Robots with their current state (SC-05, SC-13, SC-14). The Administrator also gets the deleted robots.</summary>
    [HttpGet]
    public async Task<IActionResult> GetRobots([FromQuery] RobotListQuery query, CancellationToken cancellationToken)
    {
        var operatorFloor = OperatorFloor();
        if (User.IsInRole("OPERATOR") && operatorFloor is null) return FrontendProblems.OperatorFloorNotConfigured.ToResult();

        var result = await robotService.GetRobotsAsync(query, operatorFloor, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.Validation.ToResult();
        // Position, battery, status and connection come from memory; a robot that has not reported yet uses the database row.
        var robots = result.Response!
            .Where(robot => string.IsNullOrWhiteSpace(query.Floor) || robot.Floor == query.Floor)
            .Select(robot => robot.ToFrontendRobot(live.Find(robot.RobotCode), liveCatalog)).ToList();
        // humanMarkers() of the mock: the person sent by an Operator stands next to the robot.
        var humans = (await incidents.GetHumanMarkersAsync(operatorFloor, cancellationToken))
            .Join(robots, marker => marker.RobotCode, robot => robot.Id, (marker, robot) => (object)new
            {
                incidentId = marker.IncidentId, floor = marker.Floor, x = robot.X, y = robot.Y, name = marker.Name.Split(' ').Last()
            }).ToList();
        if (!User.IsInRole("ADMIN")) return Ok(new FrontendRobotsResponse(robots, humans));
        var retired = await admin.GetRetiredAsync(cancellationToken);
        return Ok(new FrontendRobotsAdminResponse(robots, humans, retired.Select(robot => robot.ToFrontend(DateTime.UtcNow)).ToList(), await admin.GetFreshCodesAsync(cancellationToken)));
    }

    /// <summary>SC-14: state, slots by sensor, current trip, recent events and today's performance.</summary>
    [HttpGet("{code}")]
    public async Task<IActionResult> GetRobot(string code, CancellationToken cancellationToken)
    {
        var (found, denied) = await FindAsync(code, cancellationToken);
        if (denied is not null) return denied;
        var now = DateTime.UtcNow;
        var overview = await admin.GetOverviewAsync(found!.Code, true, now, cancellationToken);
        if (overview is null || await RobotAsync(found.Code, cancellationToken) is not { } robot) return FrontendProblems.RobotNotFound.ToResult();
        var board = await plans.GetTripBoardAsync(new TripListQuery { RobotId = found.Code }, null, cancellationToken);
        var trip = board.IsSuccess ? board.Response!.Active.FirstOrDefault() : null;
        var timeout = (await configuration.GetAsync(cancellationToken)).HeartbeatTimeoutSeconds;
        return Ok(overview.ToFrontendRobotDetail(robot, trip, live.Find(found.Code), timeout, now));
    }

    /// <summary>Trips, incidents and charging sessions of one robot between from and to (seven days up to now by default).</summary>
    [HttpGet("{code}/history")]
    public async Task<IActionResult> GetRobotHistory(string code, [FromQuery] RobotHistoryQuery query, CancellationToken cancellationToken)
    {
        var (found, denied) = await FindAsync(code, cancellationToken);
        if (denied is not null) return denied;
        var result = await robotService.GetRobotHistoryAsync(found!.Id, query, cancellationToken);
        if (result.IsSuccess) return Ok(result.Response!.ToFrontendHistory());
        return result.Error == RobotHistoryError.InvalidDateRange
            ? new FrontendProblem(400, "VALIDATION", "Thời điểm bắt đầu phải trước thời điểm kết thúc").ToResult()
            : FrontendProblems.RobotNotFound.ToResult();
    }

    /// <summary>Emergency STOP of a connected robot, which keeps its trip, and RESUME of the same trip (docs/02 section 4).</summary>
    [HttpPost("{code}/commands")]
    [Authorize(Policy = AuthPolicies.OperatorOrAdmin)]
    public async Task<IActionResult> QueueControlCommand(string code, [FromBody] RobotControlCommandRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var (found, denied) = await FindAsync(code, cancellationToken);
        if (denied is not null) return denied;
        var result = await controlCommands.EnqueueAsync(actorUserId, found!.Id, OperatorFloor(), request, cancellationToken);
        if (result.IsSuccess)
        {
            outbox.Wake();
            return Accepted(result.Response);
        }
        return result.Error switch
        {
            RobotControlCommandError.InvalidRequest => new FrontendProblem(400, "VALIDATION", "Lệnh phải là STOP hoặc RESUME").ToResult(),
            RobotControlCommandError.RobotNotFound => FrontendProblems.RobotNotFound.ToResult(),
            RobotControlCommandError.FloorForbidden => FrontendProblems.FloorForbidden.ToResult(),
            RobotControlCommandError.RobotNotConnected => new FrontendProblem(409, "ROBOTS_OFFLINE", $"{found.Code} đang mất kết nối").ToResult(),
            RobotControlCommandError.OpenIncident => new FrontendProblem(409, "ROBOTS_OPEN_INCIDENT", $"{found.Code} đang có sự cố chưa xử lý. Cho chạy tiếp ở màn Sự cố.").ToResult(),
            _ => throw new InvalidOperationException("Robot control command service returned an invalid result.")
        };
    }

    /// <summary>Registers a robot (saveRobot). It waits for its first state message ("Chờ kết nối").</summary>
    [HttpPost]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> CreateRobot([FromBody] SaveRobotRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var result = await admin.CreateAsync(actorUserId, request, DateTime.UtcNow, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(result.Response!.Code, result.Response.Floor);
        return StatusCode(StatusCodes.Status201Created, new FrontendRobotCreated((await RobotAsync(result.Response.Code, cancellationToken))!));
    }

    /// <summary>Home station and note; type and floor only while the robot has no history (BR-29).</summary>
    [HttpPut("{code}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> UpdateRobot(string code, [FromBody] SaveRobotRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var result = await admin.UpdateAsync(actorUserId, code, request, DateTime.UtcNow, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        if (result.Response!.Changed) await changes.ChangedAsync(result.Response.Robot.Code, result.Response.Robot.Floor);
        return Ok(new FrontendRobotUpdated((await RobotAsync(result.Response.Robot.Code, cancellationToken))!, result.Response.Changed));
    }

    /// <summary>Retires the robot: the history stays and it can come back (restore). Refused while the robot runs a trip, is in a draft plan or has an open incident.</summary>
    [HttpDelete("{code}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> DeleteRobot(string code, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var result = await admin.DeleteAsync(actorUserId, code, DateTime.UtcNow, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(result.Response!.Code, result.Response.Floor);
        return NoContent();
    }

    /// <summary>Takes a retired robot back into the team. It waits for its first state message like a new one ("Chờ kết nối").</summary>
    [HttpPost("{code}/restore")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> RestoreRobot(string code, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var result = await admin.RestoreAsync(actorUserId, code, DateTime.UtcNow, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(result.Response!.Code, result.Response.Floor);
        return Ok(new FrontendRobotCreated((await RobotAsync(result.Response.Code, cancellationToken))!));
    }

    /// <summary>A running robot finishes its trip and goes back first (pending); an idle robot is suspended at once. Sends SUSPEND.</summary>
    [HttpPost("{code}/suspend")]
    [Authorize(Policy = AuthPolicies.OperatorOrAdmin)]
    public async Task<IActionResult> SuspendRobot(string code, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var (found, denied) = await FindAsync(code, cancellationToken);
        if (denied is not null) return denied;
        var result = await admin.SuspendAsync(actorUserId, found!.Code, DateTime.UtcNow, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(found.Code, found.Floor);
        return Ok(new FrontendRobotSuspended((await RobotAsync(found.Code, cancellationToken))!, result.Response!.Pending));
    }

    /// <summary>Takes a suspended robot back into service. Sends ACTIVATE.</summary>
    [HttpPost("{code}/resume")]
    [Authorize(Policy = AuthPolicies.OperatorOrAdmin)]
    public Task<IActionResult> ResumeRobot(string code, CancellationToken cancellationToken) =>
        LifecycleAsync(code, (actor, robot) => admin.ResumeAsync(actor, robot, DateTime.UtcNow, cancellationToken), cancellationToken);

    /// <summary>rCharge: sends the robot to its home charging station (CHARGE); a robot in maintenance leaves it first (ACTIVATE).</summary>
    [HttpPost("{code}/charge")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> ChargeRobot(string code, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var (found, denied) = await FindAsync(code, cancellationToken);
        if (denied is not null) return denied;
        var now = DateTime.UtcNow;
        var (check, result) = await admin.ChargeAsync(found!.Code, now,
            robotId => chargingSessions.QueueToHomeStationAsync(robotId, actorUserId, now, cancellationToken, sendCharge: true), cancellationToken);
        if (!check.IsSuccess) return FrontendProblems.From(check).ToResult();
        if (result is { IsSuccess: false }) return FrontendProblems.From(result.Error!.Value).ToResult();
        return await ChangedAsync(found, cancellationToken);
    }

    /// <summary>Maintenance: the robot stops where it is and charging ends. Sends MAINTENANCE.</summary>
    [HttpPost("{code}/maintenance")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> MaintenanceRobot(string code, CancellationToken cancellationToken) =>
        LifecycleAsync(code, (actor, robot) => admin.MaintenanceAsync(actor, robot, DateTime.UtcNow, cancellationToken), cancellationToken);

    /// <summary>MAINTENANCE or ERROR back to AVAILABLE. Sends ACTIVATE.</summary>
    [HttpPost("{code}/back-to-service")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> BackToService(string code, CancellationToken cancellationToken) =>
        LifecycleAsync(code, (actor, robot) => admin.BackToServiceAsync(actor, robot, DateTime.UtcNow, cancellationToken), cancellationToken);

    private async Task<IActionResult> LifecycleAsync(string code, Func<Guid, string, Task<RobotWriteResult<RobotRef>>> change, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actorUserId)) return Unauthorized();
        var (found, denied) = await FindAsync(code, cancellationToken);
        if (denied is not null) return denied;
        var result = await change(actorUserId, found!.Code);
        return result.IsSuccess ? await ChangedAsync(found, cancellationToken) : FrontendProblems.From(result).ToResult();
    }

    private async Task<IActionResult> ChangedAsync(RobotRef robot, CancellationToken cancellationToken)
    {
        await changes.ChangedAsync(robot.Code, robot.Floor);
        return Ok(new { robot = await RobotAsync(robot.Code, cancellationToken) });
    }

    // The robot, and for an Operator 403 when it belongs to another floor.
    private async Task<(RobotRef? Robot, IActionResult? Denied)> FindAsync(string code, CancellationToken cancellationToken)
    {
        var operatorFloor = OperatorFloor();
        if (User.IsInRole("OPERATOR") && operatorFloor is null) return (null, FrontendProblems.OperatorFloorNotConfigured.ToResult());
        var robot = await admin.FindAsync(code, cancellationToken);
        if (robot is null) return (null, FrontendProblems.RobotNotFound.ToResult());
        if (operatorFloor is not null && robot.Floor != operatorFloor) return (null, FrontendProblems.FloorForbidden.ToResult());
        return (robot, null);
    }

    private async Task<FrontendRobot?> RobotAsync(string code, CancellationToken cancellationToken)
    {
        var result = await robotService.GetRobotsAsync(new RobotListQuery(), null, cancellationToken);
        return result.IsSuccess && result.Response!.FirstOrDefault(robot => robot.RobotCode == code) is { } item
            ? item.ToFrontendRobot(live.Find(code), liveCatalog) : null;
    }

    private string? OperatorFloor()
    {
        var floor = User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
        return string.IsNullOrWhiteSpace(floor) ? null : floor;
    }

    private bool TryGetActor(out Guid userId) => Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out userId);
}
