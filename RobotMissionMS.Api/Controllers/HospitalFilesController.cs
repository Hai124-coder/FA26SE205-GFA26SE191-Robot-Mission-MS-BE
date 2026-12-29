using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Imports;

namespace RobotMissionMS.Api.Controllers;

/// <summary>{id} is the code of a file, for example FILE-1.</summary>
[ApiController]
[Route("api/v1/hospital-files")]
[Authorize(Policy = AuthPolicies.OperatorOnly)]
public sealed class HospitalFilesController(IImportService imports, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<FrontendHospitalFiles>> List(CancellationToken cancellationToken) =>
        Ok((await imports.ListHospitalFilesAsync(User.FindFirstValue("rmms:floor"), cancellationToken)).ToFrontend(clock.GetUtcNow().UtcDateTime));

    [HttpPost("{id}/import")]
    public async Task<ActionResult<FrontendImportDraft>> Import(string id, CancellationToken cancellationToken)
    {
        if (User.FindFirstValue("rmms:floor") is not { } floor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var userId = Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
        try { return Ok((await imports.OpenHospitalFileAsync(userId, floor, id, cancellationToken)).ToFrontend()); }
        catch (ImportException exception) { return exception.Problem.ToResult(); }
    }
}
