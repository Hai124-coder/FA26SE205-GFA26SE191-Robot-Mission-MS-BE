using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.Reports.DTOs;

/// <summary>GET /reports/robot-performance (SC-23). Without dates: today (UTC day).</summary>
public sealed class RobotPerformanceQuery
{
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    [StringLength(50)] public string? Floor { get; init; }
}

public sealed record RobotPerformanceResponse(DateTime From, DateTime To, IReadOnlyList<RobotPerformanceItem> Items);

/// <summary>One robot. Rates are 0..1 or null when there is nothing to count. Score = 60% completion + 40% on time (missing parts are left out).</summary>
public sealed record RobotPerformanceItem(
    string RobotCode, string Type, string Floor, int Trips, int Done, int Failed, decimal? Completion,
    int DeadlineCount, int OnTimeCount, decimal? OnTime, int Incidents, int OpenIncidents, int ChargingSessions, int? Score);
