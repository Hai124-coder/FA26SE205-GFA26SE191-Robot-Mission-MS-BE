using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Catalog.DTOs;
using RobotMissionMS.Business.Features.Catalog.Services;
using RobotMissionMS.Business.Features.Configuration.Services;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/config")]
[Authorize]
public sealed class ConfigurationController(IConfigurationService configurationService, ICatalogAdminService admin, CatalogChangeNotifier changes,
    TimeProvider clock) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendConfig), StatusCodes.Status200OK)]
    public async Task<ActionResult<FrontendConfig>> GetConfiguration(CancellationToken cancellationToken) =>
        Ok((await configurationService.GetAsync(cancellationToken)).ToFrontendConfig());

    /// <summary>saveCfg of engine.js with the shape of GET /config. "Pin thấp" sets both the warning and the dispatch threshold.</summary>
    [HttpPut]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> UpdateConfiguration([FromBody] SaveConfigRequest request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var userId)) return Unauthorized();
        var result = await admin.UpdateConfigAsync(userId, request, clock.GetUtcNow().UtcDateTime, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        if (result.Response!.Changed) await changes.ChangedAsync("config");
        return Ok(new FrontendConfigUpdated(result.Response.Config.ToFrontendConfig(), result.Response.Changed));
    }
}
