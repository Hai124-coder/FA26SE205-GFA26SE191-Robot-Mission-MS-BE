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

/// <summary>The choices of a day or a range against first come, first served for the same queue at the same moment, both as planned when the robot left: average
/// seconds until the delivery and weighted late minutes of that queue, both per trip: a mission that waits for several trips is in the queue each time, so sums
/// would count it again and again. Count: trips with these numbers; older ones have none.</summary>
public sealed record PlanComparison(int Count, double AverageSeconds, double FirstComeSeconds, double Late, double FirstComeLate)
{
    public double? TimeSaving => FirstComeSeconds > 0 ? 1 - AverageSeconds / FirstComeSeconds : null;

    public static PlanComparison Of(IReadOnlyCollection<PlanComparison> parts)
    {
        var count = parts.Sum(part => part.Count);
        return new(count, Mean(part => part.AverageSeconds), Mean(part => part.FirstComeSeconds), Mean(part => part.Late), Mean(part => part.FirstComeLate));
        double Mean(Func<PlanComparison, double> value) => count == 0 ? 0 : parts.Sum(part => value(part) * part.Count) / count;
    }
}

/// <summary>rangeDays and repAgg of engine.js over real days only.</summary>
public sealed record OperationsReport(DateOnly From, DateOnly To, IReadOnlyList<OperationsDay> Days, OperationsTotals Totals,
    IReadOnlyDictionary<string, int> Causes, IReadOnlyList<DepartmentLate> Departments, IncidentSummary Incidents);
public sealed record OperationsDay(DateOnly Date, int Tasks, int Deliveries, int Batches, int Fallback, int Adjustments, int AdjustedBatches,
    PlanComparison Plans, double? Completion, double? AverageMinutes, int DeadlineCount, int LateCount, int Incidents, int IncidentsOpen);
public sealed record OperationsTotals(int Tasks, int Deliveries, int Batches, int Fallback, int Adjustments, int AdjustedBatches, PlanComparison Plans,
    double? Completion, double? AverageMinutes, int DeadlineCount, int LateCount, double? OnTime, double? FallbackRate, double? AdjustedRate,
    int Incidents, int IncidentsOpen);
public sealed record DepartmentLate(string Code, string Name, string Floor, int Delivered, int Late, string Cause);
public sealed record IncidentSummary(int Closed, int ByOperator, int Auto, double? AverageSeconds, double? MaxSeconds,
    IReadOnlyList<OperatorIncidents> Operators, IReadOnlyList<IncidentTypeTime> Types);
public sealed record OperatorIncidents(string Name, int Count, double AverageSeconds, double MaxSeconds);
public sealed record IncidentTypeTime(string Type, int Count, double AverageSeconds);

/// <summary>robotStats and fleetStats of engine.js since 06:00 today; Retired counts every removed robot, as S.retired.</summary>
public sealed record RobotPerformanceReport(IReadOnlyList<RobotPerformance> Robots, FleetPerformance Fleet, int Retired);
/// <summary>Done: delivered by the robot itself. ByHuman: people had to deliver what it was sent with, so for the robot it is not done.</summary>
public sealed record RobotPerformance(string Code, string Type, string TypeName, string Floor, int Done, int ByHuman, int Failed, int DeadlineCount, int LateCount,
    double? Completion, double? OnTime, double? Availability, double Distance, int Trips, int Incidents, int IncidentsOpen, int? Score);
public sealed record FleetPerformance(int? Score, int Scored, int Done, int ByHuman, int Failed, int DeadlineCount, int LateCount, double? Completion, double? OnTime,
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
