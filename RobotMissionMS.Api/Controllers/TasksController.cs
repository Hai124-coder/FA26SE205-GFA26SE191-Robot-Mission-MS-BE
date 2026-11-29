using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Tasks.DTOs;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.DataAccess.Persistence;
using Microsoft.EntityFrameworkCore;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/tasks")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class TasksController(ITaskReadService tasks, ITaskCommandService commands, RobotMissionDbContext db) : ControllerBase
{
    [HttpGet("queue")]
    public async Task<ActionResult<FrontendTaskQueue>> Queue([FromQuery] TaskQueueQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        var result = await tasks.GetQueueAsync(query, OperatorFloor(), cancellationToken);
        if (!result.IsSuccess) return ReadFailure(result.Error!.Value);
        var now = DateTimeOffset.UtcNow;
        var rows = result.Response!.Select(task => task.ToFrontendTask(now)).ToList();
        var selected = query.Filter?.Trim().ToLowerInvariant() switch
        {
            "wait" => rows.Where(task => task.Status is "PENDING" or "RESCHEDULED").ToList(),
            "run" => rows.Where(task => task.Status is "ASSIGNED" or "IN_PROGRESS").ToList(),
            "fail" => rows.Where(task => task.Status == "DELIVERY_FAILED").ToList(),
            _ => rows
        };
        var filters = new[]
        {
            new FrontendQueueFilter("all", "Tất cả", rows.Count),
            new FrontendQueueFilter("wait", "Chờ điều phối", rows.Count(task => task.Status is "PENDING" or "RESCHEDULED")),
            new FrontendQueueFilter("run", "Đang thực hiện", rows.Count(task => task.Status is "ASSIGNED" or "IN_PROGRESS")),
            new FrontendQueueFilter("fail", "Giao không thành công", rows.Count(task => task.Status == "DELIVERY_FAILED"))
        };
        var oldest = rows.Count == 0 ? 0 : rows.Max(task => task.WaitedSeconds);
        return Ok(new FrontendTaskQueue(query.Filter?.Trim().ToLowerInvariant() ?? "all", filters, selected,
            new FrontendQueueStats(rows.Count(task => task.Status is "PENDING" or "RESCHEDULED"), oldest,
                rows.Count(task => task.Status is "ASSIGNED" or "IN_PROGRESS"), rows.Count(task => task.Late),
                rows.Count(task => task.Status == "DELIVERY_FAILED")), rows.Count(task => task.Status is "PENDING" or "RESCHEDULED")));
    }

    [HttpGet]
    public async Task<ActionResult<PagedResponse<TaskListItemResponse>>> List([FromQuery] TaskListQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        var result = await tasks.GetTasksAsync(query, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response) : ReadFailure(result.Error!.Value);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<FrontendTask>> Get(string id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        var missionId = await ResolveMissionIdAsync(id, cancellationToken);
        if (missionId is null) return Problem(type: "TASK_NOT_FOUND", statusCode: 404);
        var result = await tasks.GetTaskAsync(missionId.Value, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontendTask(DateTimeOffset.UtcNow)) : ReadFailure(result.Error!.Value);
    }

    [HttpGet("{id:guid}/timeline")]
    public async Task<ActionResult<TaskTimelineResponse>> Timeline(Guid id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        var result = await tasks.GetTimelineAsync(id, OperatorFloor(), cancellationToken);
        return result.IsSuccess ? Ok(result.Response) : ReadFailure(result.Error!.Value);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<FrontendTaskAction>> Update(string id, [FromBody] UpdateTaskRequest request, CancellationToken cancellationToken)
        => await Command(id, (missionId, userId, floor) => commands.UpdateAsync(missionId, userId, floor, request, cancellationToken));

    [HttpPost("{id}/cancel")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<FrontendTaskAction>> Cancel(string id, [FromBody] CancelTaskRequest request, CancellationToken cancellationToken)
        => await Command(id, (missionId, userId, floor) => commands.CancelAsync(missionId, userId, floor, request, cancellationToken));

    [HttpPost("{id}/redeliver")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<FrontendTaskAction>> Redeliver(string id, CancellationToken cancellationToken)
        => await Command(id, (missionId, userId, floor) => commands.RedeliverAsync(missionId, userId, floor, cancellationToken));

    private string? OperatorFloor() => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
    private bool OperatorWithoutFloor() => User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(OperatorFloor());
    private async Task<ActionResult<FrontendTaskAction>> Command(string id, Func<Guid, Guid, string, Task<TaskCommandResult>> execute)
    {
        if (OperatorWithoutFloor()) return Problem(type: "OPERATOR_FLOOR_NOT_CONFIGURED", statusCode: 409);
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } floor) return Unauthorized();
        var missionId = await ResolveMissionIdAsync(id, HttpContext.RequestAborted);
        if (missionId is null) return Problem(type: "TASK_NOT_FOUND", statusCode: 404);
        var result = await execute(missionId.Value, userId, floor);
        if (!result.IsSuccess) return CommandFailure(result.Error!.Value);
        var updated = await tasks.GetTaskAsync(missionId.Value, floor, HttpContext.RequestAborted);
        if (!updated.IsSuccess) return ReadFailure(updated.Error!.Value);
        return Ok(new FrontendTaskAction(updated.Response!.ToFrontendTask(DateTimeOffset.UtcNow), true));
    }
    private Task<Guid?> ResolveMissionIdAsync(string id, CancellationToken cancellationToken) => Guid.TryParse(id, out var guid)
        ? Task.FromResult<Guid?>(guid)
        : db.Missions.AsNoTracking().Where(mission => mission.MissionCode == id).Select(mission => (Guid?)mission.Id).SingleOrDefaultAsync(cancellationToken);
    private ActionResult ReadFailure(TaskReadError error) => error switch
    {
        TaskReadError.InvalidQuery => Problem(type: "TASKS_INVALID_QUERY", statusCode: 400),
        TaskReadError.NotFound => Problem(type: "TASK_NOT_FOUND", statusCode: 404),
        TaskReadError.FloorForbidden => Problem(type: "FLOOR_FORBIDDEN", statusCode: 403),
        _ => throw new InvalidOperationException("Task service returned an invalid read result.")
    };
    private ActionResult CommandFailure(TaskCommandError error) => error switch
    {
        TaskCommandError.InvalidRequest => Problem(type: "TASKS_INVALID_REQUEST", statusCode: 400),
        TaskCommandError.NotFound => Problem(type: "TASK_NOT_FOUND", statusCode: 404),
        TaskCommandError.FloorForbidden => Problem(type: "FLOOR_FORBIDDEN", statusCode: 403),
        TaskCommandError.NotPending => Problem(type: "TASK_NOT_PENDING", statusCode: 409),
        TaskCommandError.CargoNotReturned => Problem(type: "TASK_CARGO_NOT_RETURNED", statusCode: 409),
        TaskCommandError.ItemConfigurationInvalid => Problem(type: "TASK_ITEM_CONFIGURATION_INVALID", statusCode: 409),
        _ => throw new InvalidOperationException("Task command service returned an invalid result.")
    };
}
