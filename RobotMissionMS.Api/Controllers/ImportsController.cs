using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Imports;

namespace RobotMissionMS.Api.Controllers;

/// <summary>{id} is the code of a draft, for example DR-100.</summary>
[ApiController]
[Route("api/v1/imports")]
[Authorize]
public sealed class ImportsController(IImportService imports) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
    private string? OperatorFloor => User.IsInRole("OPERATOR") ? User.FindFirstValue("rmms:floor") : null;

    /// <summary>Lots imported today, or on the given day.</summary>
    [HttpGet]
    [Authorize(Policy = AuthPolicies.OperationsRead)]
    public Task<IActionResult> List([FromQuery] DateOnly? date, CancellationToken cancellationToken) =>
        Run(async floor => Ok((await imports.ListAsync(floor, date, cancellationToken)).ToFrontend()));

    [HttpGet("template")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> DownloadTemplate(CancellationToken cancellationToken) =>
        File(await imports.CreateTemplateAsync(cancellationToken), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "RMMS_YeuCauGiaoHang_v3.xlsx");

    // Larger than the accepted file, so that a file slightly over the limit gets a readable answer.
    [HttpPost]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ImportService.MaximumUploadBytes * 2)]
    public Task<IActionResult> Import([FromForm] ImportUploadForm upload, CancellationToken cancellationToken) =>
        Run(async floor => Ok((await imports.UploadAsync(ActorId, floor!, upload.File, cancellationToken)).ToFrontend()));

    /// <summary>The draft this operator left unfinished, so the screen can show it again; null when there is none.</summary>
    [HttpGet("current")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> Current(CancellationToken cancellationToken) =>
        Run(async floor => Ok(new { draft = (await imports.GetLatestAsync(ActorId, floor!, cancellationToken))?.ToFrontend() }));

    [HttpGet("{id}")]
    [Authorize(Policy = AuthPolicies.OperationsRead)]
    public Task<IActionResult> Get(string id, CancellationToken cancellationToken) =>
        Run(async floor => Ok((await imports.GetAsync(id, floor, cancellationToken)).ToFrontend()));

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> Discard(string id, CancellationToken cancellationToken) => Run(async floor =>
    {
        await imports.DiscardAsync(id, ActorId, floor!, cancellationToken);
        return Ok(new { ok = true });
    });

    /// <summary>Creates the missions of the valid rows. When an earlier file has created some of them already, the answer in the body says what to do with those.</summary>
    [HttpPost("{id}/commit")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public Task<IActionResult> Commit(string id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] FrontendImportAnswer? answer, CancellationToken cancellationToken) =>
        Run(async floor => Ok((await imports.CommitAsync(id, ActorId, floor!, answer?.IncludeImported, cancellationToken)).ToFrontend()));

    private async Task<IActionResult> Run(Func<string?, Task<IActionResult>> action)
    {
        if (User.IsInRole("OPERATOR") && OperatorFloor is null) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        try { return await action(OperatorFloor); }
        catch (ImportException exception) { return exception.Problem.ToResult(); }
    }
}
