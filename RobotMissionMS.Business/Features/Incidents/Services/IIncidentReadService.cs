using RobotMissionMS.Business.Features.Incidents.DTOs;

namespace RobotMissionMS.Business.Features.Incidents.Services;

public interface IIncidentReadService
{
    /// <summary>filter: open, ROBOT, MISSION, SYSTEM or all; anything else is open. operatorFloor null: every floor.</summary>
    Task<IncidentListResponse> GetIncidentsAsync(string? filter, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<IncidentDetailResult> GetIncidentAsync(string code, string? operatorFloor, Guid? userId, CancellationToken cancellationToken = default);
    Task<IncidentStatsResponse> GetStatsAsync(string? operatorFloor, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IncidentHumanMarker>> GetHumanMarkersAsync(string? floor, CancellationToken cancellationToken = default);
}

public enum IncidentReadError { NotFound }

public sealed class IncidentDetailResult
{
    private IncidentDetailResult(IncidentDetailResponse? response, IncidentReadError? error) { Response = response; Error = error; }
    public IncidentDetailResponse? Response { get; }
    public IncidentReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static IncidentDetailResult Success(IncidentDetailResponse response) => new(response, null);
    public static IncidentDetailResult Failure(IncidentReadError error) => new(null, error);
}
