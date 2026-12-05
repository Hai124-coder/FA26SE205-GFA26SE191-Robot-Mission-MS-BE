using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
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
using RobotMissionMS.Business.Features.Requests.Services;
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
    IImportService imports,
    RobotMissionMS.Api.Mqtt.MqttMessageLog mqtt) : ControllerBase
{
    /// <summary>Last 80 MQTT messages for the screen "Tin nhắn MQTT" (docs/02 §12). Admin only.</summary>
    [HttpGet("mqtt-messages")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public IActionResult MqttMessages([FromQuery] bool includeState = false) =>
        DevelopmentOnly() ?? Ok(new { items = mqtt.Latest(80, includeState) });

    [HttpGet("state")]
    public IActionResult GetState() => DevelopmentOnly() ?? Ok(state.Get());

    [HttpPatch("state")]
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
        if (OperatorFloor() is not { } floor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        var userId = Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
        var rows = SampleRows.Select((cells, index) => RequestRowRules.FromCells(index + 2, cells)).ToList();
        var content = new ExcelImportFile(ExcelImportParser.CurrentTemplateVersion, rows);
        return Ok((await imports.CreateDraftAsync(userId, floor, "yeu-cau-mau-khoa.xlsx", content, cancellationToken)).ToFrontend());
    }

    // SAMPLE_ROWS of engine.js.
    private static readonly string[][] SampleRows =
    [
        ["YC-0101", "F2-WARD-A", "TH-AMOX", "45", "Cao", "10:30", "Đơn thuốc mới giường 12"], ["YC-0101", "F2-WARD-A", "VT-GAC", "100", "Cao", "10:30", ""],
        ["YC-0102", "F2-PEDS", "TH-PARA", "20", "Thường", "", "Hạ sốt ca chiều"], ["YC-0103", "F2-ICU", "TH-NORA", "30", "Khẩn", "", "Thuốc vận mạch"],
        ["YC-0104", "F2-ICU", "TH-NACL", "20", "Thường", "11:00", "Dịch truyền"], ["", "F2-SURG", "VT-TBANG", "25", "Cao", "", "Thay băng sau mổ"],
        ["YC-0106", "F2-WARD-Z", "TH-PARA", "10", "Thường", "", "Gõ sai mã khoa"], ["YC-0107", "F2-CARD", "MAY-THO", "1", "Khẩn", "", "Máy thở (thiết bị lớn)"],
        ["YC-0108", "F2-PEDS", "VT-GANG-S", "0", "Thường", "", ""], ["YC-0109", "F2-RESP", "TH-SALB", "6", "Thường", "08:00", "Hạn đã qua"]
    ];

    private IActionResult? DevelopmentOnly() => environment.IsDevelopment() ? null : FrontendProblems.NotFound.ToResult();
    private string? OperatorFloor() => User.FindFirstValue("rmms:floor");
}

public sealed class DevelopmentScenarioRequest
{
    [Required, StringLength(20)] public string? Code { get; init; }
    [StringLength(50)] public string? RobotId { get; init; }
}
