using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Development;
using RobotMissionMS.Api.Imports;
using RobotMissionMS.Business.Features.Incidents;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Development-only fixtures. Every action returns 404 outside Development.</summary>
[ApiController]
[Route("api/v1/dev")]
[Authorize]
public sealed class DevelopmentController(
    IWebHostEnvironment environment,
    DevelopmentFixtureState state,
    RobotMissionDbContext db,
    IIncidentCommandService incidents,
    IImportTemplateService imports) : ControllerBase
{
    [HttpGet("state")]
    public IActionResult GetState() => DevelopmentOnly() ?? Ok(state.Get());

    [HttpPatch("state")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public IActionResult SetState([FromBody] DevelopmentStatePatch patch) => DevelopmentOnly() ?? Ok(state.Update(patch));

    [HttpGet("scenarios")]
    public async Task<IActionResult> Scenarios([FromQuery] string? code, CancellationToken cancellationToken)
    {
        if (DevelopmentOnly() is { } denied) return denied;
        var selected = IncidentContract.Rules.ContainsKey(code ?? string.Empty) ? code!.ToUpperInvariant() : "B2";
        if (!IncidentContract.Rules.ContainsKey(selected)) selected = IncidentContract.Rules.Keys.First();
        var floor = OperatorFloor();
        var robotQuery = db.Robots.AsNoTracking().Include(robot => robot.Zone).AsQueryable();
        if (floor is not null) robotQuery = robotQuery.Where(robot => robot.Zone.Code == floor);
        var robots = await robotQuery.OrderBy(robot => robot.RobotCode).ToListAsync(cancellationToken);
        var rule = IncidentContract.Rules[selected];
        var needsRobot = rule.Category == AlertCategory.Robot || rule.Category == AlertCategory.Mission;
        var ready = needsRobot ? robots.Select(robot => new { id = robot.RobotCode, label = $"{robot.RobotCode} · {robot.Zone.Code} · {robot.State}" }).ToList() : [];
        return Ok(new
        {
            scenario = selected,
            groups = new[]
            {
                new { label = "Vận hành", items = IncidentContract.Rules.Values.Where(rule => rule.ScenarioCode.StartsWith("A") || rule.ScenarioCode.StartsWith("B")).Select(rule => new { code = rule.ScenarioCode, label = rule.AlertType }).ToList() },
                new { label = "Hệ thống", items = IncidentContract.Rules.Values.Where(rule => rule.ScenarioCode.StartsWith("E")).Select(rule => new { code = rule.ScenarioCode, label = rule.AlertType }).ToList() }
            },
            needsRobot,
            autoLabel = "Tự chọn robot",
            ready,
            forward = Array.Empty<object>(),
            hint = needsRobot ? "Chọn một robot của tầng hiện tại hoặc để Backend tự chọn." : "Tình huống hệ thống không cần robot.",
            docRows = IncidentContract.Rules.Values.Select(rule => new { code = rule.ScenarioCode, name = rule.AlertType, state = "Có thể tạo", tone = "accent", how = "Tạo fixture trong môi trường Development." }).ToList()
        });
    }

    [HttpPost("scenarios")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> CreateScenario([FromBody] DevelopmentScenarioRequest request, CancellationToken cancellationToken)
    {
        if (DevelopmentOnly() is { } denied) return denied;
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var actorId) || OperatorFloor() is not { } floor)
            return Unauthorized();
        if (!IncidentContract.Rules.ContainsKey(request.Code ?? string.Empty)) return Problem(type: "DEV_SCENARIO_NOT_FOUND", statusCode: 400);

        var rule = IncidentContract.Rules[request.Code!.Trim()];
        var robot = await db.Robots.AsNoTracking().Include(value => value.Zone)
            .Where(value => value.Zone.Code == floor && (string.IsNullOrWhiteSpace(request.RobotId) || value.RobotCode == request.RobotId))
            .OrderBy(value => value.RobotCode).FirstOrDefaultAsync(cancellationToken);
        if ((rule.Category == AlertCategory.Robot || rule.Category == AlertCategory.Mission) && robot is null)
            return Problem(type: "DEV_SCENARIO_ROBOT_NOT_FOUND", statusCode: 409);
        var zoneId = robot?.ZoneId ?? await db.Zones.AsNoTracking().Where(zone => zone.Code == floor).Select(zone => (Guid?)zone.Id).SingleOrDefaultAsync(cancellationToken);
        var created = await incidents.CreateAsync(actorId, new CreateIncidentRequest
        {
            ScenarioCode = rule.ScenarioCode,
            Message = $"Development scenario {rule.ScenarioCode} created from the API fixture.",
            ZoneId = zoneId,
            RobotId = robot?.Id
        }, cancellationToken);
        if (!created.IsSuccess) return Problem(type: $"DEV_SCENARIO_{created.Error}", statusCode: 409);
        return Ok(new { incidentId = created.Response!.AlertId.ToString("D"), messages = new[] { $"Đã tạo tình huống {rule.ScenarioCode}." } });
    }

    [HttpPost("~/api/v1/imports/sample")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> CreateImportSample(CancellationToken cancellationToken)
    {
        if (DevelopmentOnly() is { } denied) return denied;
        if (!Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) || OperatorFloor() is not { } floor) return Unauthorized();
        var department = await db.Locations.AsNoTracking().Include(location => location.Zone)
            .Where(location => location.IsActive && location.Kind == LocationKind.Dept && location.Zone.Code == floor).OrderBy(location => location.Code).FirstOrDefaultAsync(cancellationToken);
        if (department is null) return Problem(type: "DEV_SAMPLE_DEPARTMENT_NOT_FOUND", statusCode: 409);
        var item = await db.Items.AsNoTracking().Include(value => value.MissionType).ThenInclude(type => type.MissionTypePickupLocations)
            .Where(value => value.IsActive && value.MissionType.IsActive && value.MissionType.Mode == MissionMode.Batch && value.MissionType.MissionTypePickupLocations.Any(link => link.ZoneId == department.ZoneId))
            .OrderBy(value => value.Code).FirstOrDefaultAsync(cancellationToken);
        if (item is null) return Problem(type: "DEV_SAMPLE_ITEM_NOT_FOUND", statusCode: 409);
        var content = await imports.CreateAsync(cancellationToken);
        using var workbook = new XLWorkbook(new MemoryStream(content));
        var sheet = workbook.Worksheet("YeuCau");
        for (var row = 5; row < 15; row++)
        {
            sheet.Cell(row, 1).Value = $"YC-DEMO-{DateTime.UtcNow:HHmmss}-{row}";
            sheet.Cell(row, 2).Value = department.Code;
            sheet.Cell(row, 3).Value = item.Code;
            sheet.Cell(row, 4).Value = 1;
            sheet.Cell(row, 5).Value = "NORMAL";
            sheet.Cell(row, 6).Value = string.Empty;
            sheet.Cell(row, 7).Value = "Development sample";
        }
        await using var output = new MemoryStream();
        workbook.SaveAs(output); output.Position = 0;
        var file = new FormFile(output, 0, output.Length, "file", "yeu-cau-mau-khoa.xlsx");
        try { return Ok((await imports.ImportAsync(userId, floor, file, cancellationToken)).ToFrontendDraft()); }
        catch (InvalidOperationException error) { return Problem(type: error.Message, statusCode: 400); }
    }

    private IActionResult? DevelopmentOnly() => environment.IsDevelopment() ? null : NotFound();
    private string? OperatorFloor() => User.FindFirstValue("rmms:floor");
}

public sealed class DevelopmentScenarioRequest
{
    [Required, StringLength(20)] public string? Code { get; init; }
    [StringLength(50)] public string? RobotId { get; init; }
}
