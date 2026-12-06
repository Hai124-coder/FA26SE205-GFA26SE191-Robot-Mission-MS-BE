using RobotMissionMS.Business.Features.ActivityLogs.DTOs;

namespace RobotMissionMS.Business.Features.ActivityLogs.Services;

public interface IActivityLogService
{
    Task<ActivityLogPage> GetAsync(ActivityLogQuery query, CancellationToken cancellationToken = default);
    /// <summary>Latest lines of the operation feed. Without a floor: every floor.</summary>
    Task<IReadOnlyList<OperationEventResponse>> GetEventsAsync(string? floor, DateTime? since, CancellationToken cancellationToken = default);
    Task<ActivityLogExport> ExportAsync(ActivityLogQuery query, CancellationToken cancellationToken = default);
    Task<ActivityLogFacets> GetFacetsAsync(CancellationToken cancellationToken = default);
}
