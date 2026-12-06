using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Reports.DTOs;

/// <summary>todayStats of engine.js: missions of the day (Vietnam), open incidents and completions per hour from 06:00.</summary>
public sealed record DashboardOverview(int Total, int Done, int Failed, int Running, int Queued, int DeadlineCount, int LateCount,
    IReadOnlyList<string> Overdue, int IncidentsToday, IReadOnlyList<DashboardIncident> OpenIncidents, IReadOnlyList<MissionTypeName> Types,
    IReadOnlyList<DashboardHour> ByHour, int NowHour, IReadOnlyList<DashboardRobotJob> Jobs);
public sealed record DashboardIncident(string Code, string Type, string? RobotCode, DateTime CreatedAt);
public sealed record DashboardHour(int Hour, IReadOnlyDictionary<string, int> Done);
public sealed record DashboardRobotJob(string RobotCode, TripKind Kind, string? StopName);
public sealed record MissionTypeName(string Code, string Name);

public sealed record OperationsReportQuery(DateOnly? From, DateOnly? To, string? Floor);

/// <summary>rangeDays and repAgg of engine.js over real days only.</summary>
public sealed record OperationsReport(DateOnly From, DateOnly To, IReadOnlyList<OperationsDay> Days, OperationsTotals Totals,
    IReadOnlyDictionary<string, int> Causes, IReadOnlyList<DepartmentLate> Departments, IncidentSummary Incidents);
public sealed record OperationsDay(DateOnly Date, int Tasks, int Deliveries, int Batches, int Fallback, int Adjustments, int AdjustedBatches,
    double Ai, double Baseline, double? Completion, double? AverageMinutes, int DeadlineCount, int LateCount, int Incidents, int IncidentsOpen);
public sealed record OperationsTotals(int Tasks, int Deliveries, int Batches, int Fallback, int Adjustments, int AdjustedBatches, double Ai, double Baseline,
    double? Completion, double? AverageMinutes, int DeadlineCount, int LateCount, double? OnTime, double? Saving, double? FallbackRate, double? AdjustedRate,
    int Incidents, int IncidentsOpen);
public sealed record DepartmentLate(string Code, string Name, string Floor, int Delivered, int Late, string Cause);
public sealed record IncidentSummary(int Closed, int ByOperator, int Auto, double? AverageSeconds, double? MaxSeconds,
    IReadOnlyList<OperatorIncidents> Operators, IReadOnlyList<IncidentTypeTime> Types);
public sealed record OperatorIncidents(string Name, int Count, double AverageSeconds, double MaxSeconds);
public sealed record IncidentTypeTime(string Type, int Count, double AverageSeconds);

/// <summary>robotStats and fleetStats of engine.js since 06:00 today; Retired counts every removed robot, as S.retired.</summary>
public sealed record RobotPerformanceReport(IReadOnlyList<RobotPerformance> Robots, FleetPerformance Fleet, int Retired);
public sealed record RobotPerformance(string Code, string Type, string TypeName, string Floor, int Done, int Failed, int DeadlineCount, int LateCount,
    double? Completion, double? OnTime, double? Availability, double Distance, int Trips, int Incidents, int IncidentsOpen, int? Score);
public sealed record FleetPerformance(int? Score, int Scored, int Done, int Failed, int DeadlineCount, int LateCount, double? Completion, double? OnTime,
    double? Availability);

public enum SupervisorReportError { InvalidQuery, RangeTooLarge, FloorNotFound }

public sealed class SupervisorReportResult<T>
{
    private SupervisorReportResult(T? response, SupervisorReportError? error) { Response = response; Error = error; }
    public T? Response { get; }
    public SupervisorReportError? Error { get; }
    public bool IsSuccess => Error is null;
    public static SupervisorReportResult<T> Success(T response) => new(response, null);
    public static SupervisorReportResult<T> Failure(SupervisorReportError error) => new(default, error);
}
