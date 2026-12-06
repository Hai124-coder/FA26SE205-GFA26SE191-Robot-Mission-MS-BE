using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Reports.DTOs;
using RobotMissionMS.Business.Features.Reports.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>SC-21 Báo cáo vận hành and SC-23 Hiệu suất robot. Days are days of Vietnam; from and to are yyyy-MM-dd, both included.</summary>
[ApiController]
[Route("api/v1/reports")]
[Authorize(Policy = AuthPolicies.SupervisorOnly)]
public sealed class ReportsController(ISupervisorReportService reports, TimeProvider clock) : ControllerBase
{
    [HttpGet("operations")]
    [ProducesResponseType(typeof(FrontendReport), StatusCodes.Status200OK)]
    public async Task<IActionResult> Operations([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? floor, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var result = await reports.GetOperationsAsync(new OperationsReportQuery(from, to, floor), now, cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontend(now)) : Failure(result.Error!.Value).ToResult();
    }

    /// <summary>csv: one row per day. xlsx: Tổng hợp, Theo ngày, Giao trễ theo khoa, Sự cố theo Operator.</summary>
    [HttpGet("operations/export")]
    [Produces("text/csv", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    public async Task<IActionResult> Export([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? floor, [FromQuery] string? format,
        CancellationToken cancellationToken)
    {
        var kind = format?.Trim().ToLowerInvariant();
        if (kind is not ("csv" or "xlsx")) return new FrontendProblem(400, "REPORT_FORMAT_INVALID", "Chỉ xuất được báo cáo dạng .csv hoặc .xlsx").ToResult();
        var now = clock.GetUtcNow().UtcDateTime;
        var result = await reports.GetOperationsAsync(new OperationsReportQuery(from, to, floor), now, cancellationToken);
        if (!result.IsSuccess) return Failure(result.Error!.Value).ToResult();
        var name = $"RMMS_bao-cao-van-hanh_{VietnamTime.Local(now):yyyyMMdd'-'HHmm}.{kind}";
        return kind == "csv"
            ? File(result.Response!.ToCsv(), "text/csv; charset=utf-8", name)
            : File(result.Response!.ToXlsx(string.IsNullOrWhiteSpace(floor) ? null : floor.Trim(), now),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name);
    }

    [HttpGet("robot-performance")]
    [ProducesResponseType(typeof(FrontendPerformance), StatusCodes.Status200OK)]
    public async Task<IActionResult> RobotPerformance([FromQuery] string? floor, CancellationToken cancellationToken)
    {
        var result = await reports.GetRobotPerformanceAsync(floor, clock.GetUtcNow().UtcDateTime, cancellationToken);
        return result.IsSuccess ? Ok(result.Response!.ToFrontend(string.IsNullOrWhiteSpace(floor) || floor == "all" ? null : floor.Trim()))
            : Failure(result.Error!.Value).ToResult();
    }

    private static FrontendProblem Failure(SupervisorReportError error) => error switch
    {
        SupervisorReportError.InvalidQuery => new(400, "REPORT_INVALID_QUERY", "Khoảng ngày của báo cáo không hợp lệ"),
        SupervisorReportError.RangeTooLarge => new(400, "REPORT_RANGE_TOO_LARGE", $"Chỉ xem được báo cáo trong tối đa {OperationsMetrics.MaxReportDays} ngày mỗi lần"),
        SupervisorReportError.FloorNotFound => FrontendProblems.FloorNotFound,
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };
}
