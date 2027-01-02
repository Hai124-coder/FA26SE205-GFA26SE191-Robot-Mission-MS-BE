using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Development;
using RobotMissionMS.Api.Imports;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Requests.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>Development-only fixtures. Every action returns 404 outside Development.</summary>
[ApiController]
[Route("api/v1/dev")]
[Authorize]
public sealed class DevelopmentController(
    IWebHostEnvironment environment,
    DevelopmentFixtureState state,
    DevelopmentScenarios scenarios,
    IImportService imports,
    MqttMessageLog mqtt) : ControllerBase
{
    [HttpGet("state")]
    public IActionResult GetState() => DevelopmentOnly() ?? Ok(state.Get());

    [HttpPatch("state")]
    public IActionResult SetState([FromBody] DevelopmentStatePatch patch) => DevelopmentOnly() ?? Ok(state.Update(patch));

    /// <summary>Màn Tin nhắn MQTT: the 80 newest messages taken from the broker; the periodic robot state only with includeState.</summary>
    [HttpGet("mqtt-messages")]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public IActionResult MqttMessages([FromQuery] bool includeState = false) =>
        DevelopmentOnly() ?? Ok(new FrontendMqttMessagesResponse(mqtt.Recent(FrontendMqttMessagesResponse.Limit, includeState).Select(entry => entry.ToFrontend()).ToList()));

    /// <summary>Khung "Giả lập tình huống": scenarios by group, robots in the needed state, hint and the table of the document.</summary>
    [HttpGet("scenarios")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> Scenarios([FromQuery] string? code, CancellationToken cancellationToken)
    {
        if (DevelopmentOnly() is { } denied) return denied;
        if (OperatorFloor() is not { } floor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        return Ok(await scenarios.DescribeAsync(code, floor, cancellationToken));
    }

    [HttpPost("scenarios")]
    [Authorize(Policy = AuthPolicies.OperatorOnly)]
    public async Task<IActionResult> CreateScenario([FromBody] DevelopmentScenarioRequest request, CancellationToken cancellationToken)
    {
        if (DevelopmentOnly() is { } denied) return denied;
        if (OperatorFloor() is not { } floor) return FrontendProblems.OperatorFloorNotConfigured.ToResult();
        if (!DevelopmentScenarios.Exists(request.Code?.Trim())) return new FrontendProblem(400, "VALIDATION", "Không có tình huống này").ToResult();
        var userId = Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
        var (incidentId, messages) = await scenarios.RunAsync(request.Code!.Trim(), request.RobotId?.Trim(), userId, floor, cancellationToken);
        return Ok(new { incidentId, messages = messages.Select(item => new { message = item.Message, kind = item.Kind }).ToList() });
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
        ["YC-0101", "F2-WARD-A", "TH-AMOX", "45", "Thường", "10:30", "Đơn thuốc mới giường 12"], ["YC-0101", "F2-WARD-A", "VT-GAC", "100", "Thường", "10:30", ""],
        ["YC-0102", "F2-PEDS", "TH-PARA", "20", "Thường", "", "Hạ sốt ca chiều"], ["YC-0103", "F2-ICU", "TH-NORA", "30", "Khẩn", "", "BS trực ICU yêu cầu: tụt huyết áp"],
        ["YC-0104", "F2-ICU", "TH-NACL", "20", "Thường", "11:00", "Dịch truyền"], ["", "F2-SURG", "VT-TBANG", "25", "Thường", "", "Thay băng sau mổ"],
        ["YC-0106", "F2-WARD-Z", "TH-PARA", "10", "Thường", "", "Gõ sai mã khoa"], ["YC-0107", "F2-CARD", "MAY-THO", "1", "Khẩn", "", "Máy thở (thiết bị lớn)"],
        ["YC-0108", "F2-PEDS", "VT-GANG-S", "0", "Thường", "", ""], ["YC-0109", "F2-RESP", "TH-SALB", "6", "Thường", "08:00", "Giờ hẹn đã qua"]
    ];

    private IActionResult? DevelopmentOnly() => environment.IsDevelopment() ? null : FrontendProblems.NotFound.ToResult();
    private string? OperatorFloor() => User.FindFirstValue("rmms:floor");
}

public sealed class DevelopmentScenarioRequest
{
    [Required, StringLength(20)] public string? Code { get; init; }
    [StringLength(50)] public string? RobotId { get; init; }
}
