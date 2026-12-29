using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.Tasks.DTOs;
using RobotMissionMS.Business.Features.Tasks.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>{id} is the mission code, for example NV-1000.</summary>
[ApiController]
[Route("api/v1/tasks")]
[Authorize(Policy = AuthPolicies.OperationsRead)]
public sealed class TasksController(ITaskReadService tasks, ITaskCommandService commands, TimeProvider clock) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
    private string? OperatorFloor => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private bool OperatorWithoutFloor => User.IsInRole("OPERATOR") && string.IsNullOrWhiteSpace(OperatorFloor);

    [HttpGet("queue")]
    public async Task<ActionResult<FrontendTaskQueue>> Queue([FromQuery] TaskQueueQuery query, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await tasks.GetQueueAsync(query, OperatorFloor, cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontend(query.Filter)) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    /// <summary>The list of docs/02; view=history gives SC-19 (tab, q, from, to as dates).</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] TaskListQuery query, [FromQuery] string? view, [FromQuery] string? tab,
        [FromQuery] TaskHistoryQuery history, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        if (view == "history")
        {
            var rows = await tasks.GetHistoryAsync(history, OperatorFloor, cancellationToken);
            return rows.IsSuccess ? Ok(rows.Response!.ToFrontend(tab, Now)) : FrontendProblems.From(rows.Error!.Value).ToResult();
        }
        var result = await tasks.GetTasksAsync(query, OperatorFloor, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result.Error!.Value).ToResult();
        var page = result.Response!;
        return Ok(new FrontendTasksResponse(page.Items.Select(task => task.ToFrontend()).ToList(), page.Page, page.PageSize, page.Total));
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<FrontendTask>> Get(string id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await tasks.GetTaskAsync(id, OperatorFloor, cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontend()) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    [HttpGet("{id}/timeline")]
    public async Task<ActionResult<FrontendTimeline>> Timeline(string id, CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await tasks.GetTimelineAsync(id, OperatorFloor, cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontend(Now)) : FrontendProblems.From(result.Error!.Value).ToResult();
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> Update(string id, [FromBody] FrontendTaskForm form, CancellationToken cancellationToken) =>
        RunAsync(id, floor => commands.UpdateAsync(id, ActorId, floor, form.ToRequest(), cancellationToken),
            (task, changed) => new FrontendTaskMutation(task, changed), cancellationToken);

    [HttpPost("{id}/cancel")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> Cancel(string id, [FromBody] CancelTaskRequest request, CancellationToken cancellationToken) =>
        RunAsync(id, floor => commands.CancelAsync(id, ActorId, floor, request, cancellationToken), (task, _) => new FrontendTaskResponse(task), cancellationToken);

    [HttpPost("{id}/redeliver")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> Redeliver(string id, CancellationToken cancellationToken) =>
        RunAsync(id, floor => commands.RedeliverAsync(id, ActorId, floor, cancellationToken), (task, _) => new FrontendTaskResponse(task), cancellationToken);

    private async Task<IActionResult> RunAsync(string id, Func<string, Task<TaskCommandResult>> command, Func<FrontendTask, bool, object> response,
        CancellationToken cancellationToken)
    {
        if (OperatorWithoutFloor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await command(OperatorFloor!);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        var task = await tasks.GetTaskAsync(id, OperatorFloor, cancellationToken);
        return task.IsSuccess ? Ok(response(task.Response!.ToFrontend(), result.Changed)) : FrontendProblems.From(task.Error!.Value).ToResult();
    }
}
