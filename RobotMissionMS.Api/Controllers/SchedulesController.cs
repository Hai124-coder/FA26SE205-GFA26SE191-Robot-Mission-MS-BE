using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Configuration.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.Schedules.DTOs;
using RobotMissionMS.Business.Features.Schedules.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>SC-15 Lịch định kỳ by schedule code (LD-01). Operator writes on its own floor; Supervisor and Administrator read every floor.</summary>
[ApiController]
[Route("api/v1/schedules")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class SchedulesController(IScheduleService service, IRobotService robots, IConfigurationService configuration, ScheduleChangeNotifier changes)
    : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? floor, CancellationToken cancellationToken)
    {
        var operatorFloor = OperatorFloor();
        if (User.IsInRole("OPERATOR") && operatorFloor is null) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var schedules = await service.ListAsync(operatorFloor ?? (string.IsNullOrWhiteSpace(floor) ? null : floor.Trim()), cancellationToken);
        var context = await ContextAsync(cancellationToken);
        return Ok(new FrontendSchedulesResponse(schedules.Select(schedule => schedule.ToFrontendSchedule(context)).ToList()));
    }

    /// <summary>saveSched: type, floor, time and recurrence; the route is the floor's points unless stops are given.</summary>
    [HttpPost]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> Create([FromBody] ScheduleRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetOperator(out var userId, out var floor, out var denied)) return denied!;
        var result = await service.CreateAsync(userId, floor, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        var context = await ContextAsync(cancellationToken);
        var created = result.Response!;
        var schedule = created.ToFrontendSchedule(context);
        await changes.ChangedAsync(schedule.Id);
        return StatusCode(StatusCodes.Status201Created, new FrontendScheduleChanged(schedule, true, FrontendScheduleMapper.CreatedMessages(created, context)));
    }

    [HttpPut("{code}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> Update(string code, [FromBody] ScheduleRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetOperator(out var userId, out var floor, out var denied)) return denied!;
        return await ChangedAsync(await service.UpdateAsync(code, userId, floor, request, cancellationToken), cancellationToken);
    }

    /// <summary>schedToggle. Body {active}; {isActive} of the first version is still read.</summary>
    [HttpPatch("{code}/status")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> SetStatus(string code, [FromBody] ScheduleStatusRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetOperator(out var userId, out var floor, out var denied)) return denied!;
        if ((request.Active ?? request.IsActive) is not { } active)
            return new FrontendProblem(400, "SCHEDULES_INVALID_REQUEST", "Thiếu trạng thái bật hoặc tắt của lịch").ToResult();
        return await ChangedAsync(await service.SetStatusAsync(code, userId, floor, active, cancellationToken), cancellationToken);
    }

    [HttpDelete("{code}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> Delete(string code, CancellationToken cancellationToken)
    {
        if (!TryGetOperator(out var userId, out var floor, out var denied)) return denied!;
        var result = await service.DeleteAsync(code, userId, floor, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        await changes.ChangedAsync(code);
        return NoContent();
    }

    /// <summary>schedRun: one run now. The same Idempotency-Key gives the same run; without one every call is a new run.</summary>
    [HttpPost("{code}/run")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> Run(string code, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (!TryGetOperator(out var userId, out var floor, out var denied)) return denied!;
        var result = await service.RunAsync(code, userId, floor, idempotencyKey, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        var schedule = result.Response!.ToFrontendSchedule(await ContextAsync(cancellationToken));
        await changes.ChangedAsync(schedule.Id);
        return Ok(new FrontendScheduleChanged(schedule, true, FrontendScheduleMapper.RunMessages(result, schedule)));
    }

    private async Task<IActionResult> ChangedAsync(ScheduleWriteResult result, CancellationToken cancellationToken)
    {
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        var schedule = result.Response!.ToFrontendSchedule(await ContextAsync(cancellationToken));
        if (result.Changed) await changes.ChangedAsync(schedule.Id);
        return Ok(new FrontendScheduleChanged(schedule, result.Changed, []));
    }

    private async Task<FrontendScheduleContext> ContextAsync(CancellationToken cancellationToken)
    {
        var list = await robots.GetRobotsAsync(new RobotListQuery(), null, cancellationToken);
        var settings = await configuration.GetAsync(cancellationToken);
        return new FrontendScheduleContext(list.IsSuccess ? list.Response! : [], settings.WarningBatteryPercent, settings.ScheduleMaxWaitMinutes, DateTime.UtcNow);
    }

    private string? OperatorFloor()
    {
        var floor = User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
        return string.IsNullOrWhiteSpace(floor) ? null : floor;
    }

    private bool TryGetOperator(out Guid userId, out string floor, out IActionResult? denied)
    {
        floor = OperatorFloor() ?? string.Empty;
        denied = null;
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out userId)) denied = Unauthorized();
        else if (floor.Length == 0) denied = FrontendProblems.OperatorFloorNotConfigured.ToResult();
        return denied is null;
    }
}
