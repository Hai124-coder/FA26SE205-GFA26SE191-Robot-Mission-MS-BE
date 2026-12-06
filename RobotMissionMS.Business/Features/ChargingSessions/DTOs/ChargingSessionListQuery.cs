using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.ChargingSessions.DTOs;

public sealed class ChargingSessionListQuery
{
    /// <summary>Robot code (MED-01).</summary>
    public string? RobotId { get; init; }
    /// <summary>Station code (location code) or name.</summary>
    public string? Station { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    [Range(1, int.MaxValue)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}
