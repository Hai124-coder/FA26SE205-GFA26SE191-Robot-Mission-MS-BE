using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.DTOs;
using RobotMissionMS.Business.Features.ActivityLogs.Services;

namespace RobotMissionMS.Api.Controllers;

/// <summary>SC-07 Nhật ký: newest first, filtered on the server by who, action label and free text.</summary>
[ApiController]
[Route("api/v1/logs")]
[Authorize(Policy = AuthPolicies.SupervisorOrAdmin)]
public sealed class LogsController(IActivityLogService logs, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(FrontendLogsResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] FrontendLogQuery query, CancellationToken cancellationToken)
    {
        var result = await logs.GetAsync(query.ToQuery(), cancellationToken);
        if (!result.IsSuccess) return Failure(result.Error!.Value).ToResult();
        var page = result.Response!;
        return Ok(page.Items.ToFrontendLogs(page.Page, page.PageSize, page.Total, await logs.GetFacetsAsync(cancellationToken), clock.GetUtcNow().UtcDateTime));
    }

    /// <summary>The same lines as the screen, without the 300 limit, as a CSV that Excel opens.</summary>
    [HttpGet("export")]
    [Produces("text/csv")]
    public async Task<IActionResult> Export([FromQuery] FrontendLogQuery query, CancellationToken cancellationToken)
    {
        var result = await logs.ExportAsync(query.ToQuery(), cancellationToken);
        if (!result.IsSuccess) return Failure(result.Error!.Value).ToResult();
        var now = clock.GetUtcNow().UtcDateTime;
        var name = $"RMMS_nhat-ky_{VietnamTime.Local(now):yyyyMMdd'-'HHmm}.csv";
        return File(FrontendLogContractMapper.ToCsv(result.Items!.Select(item => item.ToFrontendLog(now))), "text/csv; charset=utf-8", name);
    }

    private static FrontendProblem Failure(ActivityLogQueryError error) => error switch
    {
        ActivityLogQueryError.InvalidQuery => new(400, "ACTIVITY_LOG_INVALID_QUERY", "Bộ lọc nhật ký không hợp lệ"),
        ActivityLogQueryError.RangeTooLarge => new(400, "ACTIVITY_LOG_RANGE_TOO_LARGE", "Chỉ xem được nhật ký trong tối đa 93 ngày mỗi lần"),
        ActivityLogQueryError.ExportLimitExceeded => new(409, "LOG_EXPORT_LIMIT_EXCEEDED", "Quá 50.000 dòng. Hãy lọc bớt rồi xuất lại."),
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };
}
