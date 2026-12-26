using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.Business.Features.Tasks.Services;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/requests")]
[Authorize]
public sealed class RequestsController(IRequestService requests, ITaskReadService tasks) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
    private string? OperatorFloor => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;

    /// <summary>An invalid form is a normal answer here: 200 with valid = false and the reason.</summary>
    [HttpPost("preview")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<FrontendRequestRow>> Preview([FromBody] FrontendRequestForm form, CancellationToken cancellationToken)
    {
        if (OperatorFloor is not { } floor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        return Ok((await requests.PreviewAsync(floor, form.ToInput(), cancellationToken)).ToFrontend());
    }

    /// <summary>The same Idempotency-Key with the same form gives the same order; without one every call is a new order.</summary>
    [HttpPost]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<ActionResult<FrontendRequestDetail>> Create([FromBody] FrontendRequestForm form, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (OperatorFloor is not { } floor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var created = await requests.CreateAsync(ActorId, floor, form.ToInput(), idempotencyKey, form.ConfirmDuplicate == true, cancellationToken);
        if (created.Similar is { } similar) return FrontendProblems.RequestDuplicate(similar).ToResult();
        if (created.RequestCode is not { } code) return FrontendProblems.InvalidRequestRow(created.Row.ErrorText()!).ToResult();
        var result = await tasks.GetByRequestAsync(code, floor, cancellationToken);
        return Created($"/api/v1/requests/{code}", new FrontendRequestDetail(code, result.Response!.Select(task => task.ToFrontend()).ToList()));
    }

    [HttpGet("{requestCode}")]
    [Authorize(Policy = AuthPolicies.OperationsRead)]
    public async Task<ActionResult<FrontendRequestDetail>> Get(string requestCode, CancellationToken cancellationToken)
    {
        if (User.IsInRole("OPERATOR") && OperatorFloor is null) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var result = await tasks.GetByRequestAsync(requestCode, OperatorFloor, cancellationToken);
        return result.Error switch
        {
            null => Ok(new FrontendRequestDetail(requestCode, result.Response!.Select(task => task.ToFrontend()).ToList())),
            TaskReadError.FloorForbidden => FrontendProblems.FloorForbidden.ToResult(),
            _ => FrontendProblems.RequestNotFound.ToResult()
        };
    }
}
