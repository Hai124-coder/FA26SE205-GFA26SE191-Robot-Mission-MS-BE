using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Imports;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Catalog.DTOs;
using RobotMissionMS.Business.Features.Catalog.Services;
using RobotMissionMS.Business.Features.Items.DTOs;
using RobotMissionMS.Business.Features.Items.Services;

namespace RobotMissionMS.Api.Controllers;

[ApiController]
[Route("api/v1/items")]
[Authorize]
public sealed class ItemsController(IItemCatalogService itemCatalogService, ICatalogAdminService admin, CatalogChangeNotifier changes) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendItemsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<FrontendItemsResponse>> GetItems([FromQuery] ItemListQuery query,
        CancellationToken cancellationToken)
    {
        var result = await itemCatalogService.GetItemsAsync(query, cancellationToken);
        return result.IsSuccess
            ? Ok(result.Response!.ToFrontendItems(ExcelImportParser.CurrentTemplateVersion))
            : FrontendProblems.Validation.ToResult();
    }

    /// <summary>A new item of a batch mission type; capPerSlot × kg must fit the load per slot of its robot type.</summary>
    [HttpPost]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> CreateItem([FromBody] SaveItemRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return await DoneAsync(await admin.CreateItemAsync(userId, request, DateTime.UtcNow, cancellationToken), StatusCodes.Status201Created);
    }

    /// <summary>saveItem of engine.js. The code and the mission type never change; tasks already created keep their quantities.</summary>
    [HttpPut("{code}")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> UpdateItem(string code, [FromBody] SaveItemRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return await DoneAsync(await admin.UpdateItemAsync(userId, code, request, DateTime.UtcNow, cancellationToken));
    }

    [HttpPatch("{code}/status")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public async Task<IActionResult> UpdateStatus(string code, [FromBody] SetActiveRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return await DoneAsync(await admin.SetItemActiveAsync(userId, code, request.Active, DateTime.UtcNow, cancellationToken));
    }

    private async Task<IActionResult> DoneAsync(CatalogWriteResult<ItemSaved> result, int status = StatusCodes.Status200OK)
    {
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        if (result.Response!.Changed) await changes.ChangedAsync("items");
        return StatusCode(status, new FrontendItemUpdated(result.Response.Item.ToFrontendItem(), result.Response.Item.IsActive, result.Response.Changed));
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out userId);
}
