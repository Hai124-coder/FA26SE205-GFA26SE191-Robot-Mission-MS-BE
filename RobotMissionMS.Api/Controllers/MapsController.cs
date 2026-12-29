using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Maps.DTOs;
using RobotMissionMS.Business.Features.Maps.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Navigation map of a floor (docs/03 D1–D4): versions by number, edges by "{from}~{to}".</summary>
[ApiController]
[Route("api/v1/floors")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public sealed class MapsController(IMapService mapService, MapChangeNotifier changes) : ControllerBase
{
    private const long MaxMapPackageSize = 2 * 1024 * 1024;

    [HttpGet("{floorCode}/map-versions")]
    [ProducesResponseType(typeof(FrontendMapVersionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FrontendMapVersionsResponse>> GetVersions(string floorCode, CancellationToken cancellationToken)
    {
        var result = await mapService.GetVersionsAsync(floorCode, cancellationToken);
        return result.IsSuccess
            ? Ok(new FrontendMapVersionsResponse(result.Response!.Select(version => version.ToFrontendMapVersion()).ToList()))
            : FrontendProblems.From(result).ToResult();
    }

    /// <summary>A JSON file (field "file") becomes a draft; MAP_INVALID lists what is wrong in it.</summary>
    [HttpPost("{floorCode}/map-versions")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(FrontendMapImportResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FrontendMapImportResponse>> ImportDraft(string floorCode, [FromForm] MapPackageUploadForm upload,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var file = upload.File;
        if (file is null || file.Length == 0) return FrontendProblems.ImportNoFile.ToResult();
        if (file.Length > MaxMapPackageSize) return new FrontendProblem(413, "PAYLOAD_TOO_LARGE", "File bản đồ lớn hơn 2 MB").ToResult();
        if (!Path.GetExtension(file.FileName).Equals(".json", StringComparison.OrdinalIgnoreCase))
            return FrontendProblems.MapInvalid(["File bản đồ phải là file .json"]).ToResult();

        MapImportRequest? request;
        try
        {
            await using var stream = file.OpenReadStream();
            request = await JsonSerializer.DeserializeAsync<MapImportRequest>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                cancellationToken);
        }
        catch (JsonException)
        {
            return FrontendProblems.MapInvalid(["Không đọc được nội dung JSON"]).ToResult();
        }
        if (request is null) return FrontendProblems.MapInvalid(["File không có bản đồ"]).ToResult();

        var result = await mapService.ImportDraftAsync(userId, floorCode, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        var imported = result.Response!;
        await changes.ChangedAsync(floorCode);
        return StatusCode(StatusCodes.Status201Created, new FrontendMapImportResponse(imported.MapVersion.ToFrontendMapVersion(),
            imported.Warnings, imported.AffectedLocationCodes));
    }

    /// <summary>
    /// Refused when a location loses its node (MAP_NODE_IN_USE), when a node moves away from the Webots world (MAP_WORLD_MISMATCH), and while the
    /// floor is in use: a floor that has a map needs maintenance mode and no running trip (MAP_NEEDS_MAINTENANCE).
    /// </summary>
    [HttpPost("{floorCode}/map-versions/{versionNo:int}/publish")]
    [ProducesResponseType(typeof(FrontendMapVersion), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<FrontendMapVersion>> Publish(string floorCode, int versionNo, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await mapService.PublishAsync(userId, floorCode, versionNo, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(floorCode);
        return Ok(result.Response!.ToFrontendMapVersion());
    }

    [HttpPatch("{floorCode}/edges/{edgeCode}")]
    [ProducesResponseType(typeof(MapEdgeUpdateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MapEdgeUpdateResponse>> UpdateEdge(string floorCode, string edgeCode, [FromBody] UpdateMapEdgeRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await mapService.UpdateEdgeAsync(userId, floorCode, edgeCode, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(floorCode);
        return Ok(result.Response);
    }

    /// <summary>D4: no new trip goes out on the floor; DRAINING while trips still run, MAINTENANCE after.</summary>
    [HttpPost("{floorCode}/maintenance")]
    [ProducesResponseType(typeof(FloorMaintenanceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FloorMaintenanceResponse>> UpdateMaintenance(string floorCode, [FromBody] UpdateFloorMaintenanceRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await mapService.UpdateMaintenanceAsync(userId, floorCode, request, cancellationToken);
        if (!result.IsSuccess) return FrontendProblems.From(result).ToResult();
        await changes.ChangedAsync(floorCode);
        return Ok(result.Response);
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out userId);
}
