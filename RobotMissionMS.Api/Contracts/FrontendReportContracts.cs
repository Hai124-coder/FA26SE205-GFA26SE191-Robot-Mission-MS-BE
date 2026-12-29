using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Incidents;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Reports.DTOs;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Api.Contracts;

/// <summary>SC-20 Tổng quan (pgDash). Robot state and battery come from the live robots of the screen.</summary>
public sealed record FrontendDashboard(FrontendDashboardKpi Kpi, IReadOnlyList<FrontendDashboardIncident> Incidents, int IncidentsToday,
    IReadOnlyList<string> Overdue, int LowBat, IReadOnlyList<FrontendChartSeries> Series, IReadOnlyList<FrontendHourRow> ByHour, int NowHour,
    IReadOnlyDictionary<string, FrontendRobotJob> Jobs);
public sealed record FrontendDashboardKpi(int Total, int Done, int Failed, int Run, int Queue, int DlN, int LateN, double? Ontime);
public sealed record FrontendDashboardIncident(string Id, string TypeName, string? Robot, long OpenSeconds);
public sealed record FrontendChartSeries(string Key, string Name, string Color);
public sealed record FrontendHourRow(int H, IReadOnlyList<int> V);
public sealed record FrontendRobotJob(string Kind, string? Place);

/// <summary>SC-21 Báo cáo vận hành (pgReport): one row per day and the sums of repAgg.</summary>
public sealed record FrontendReport(string From, string To, int SampleDays, IReadOnlyList<FrontendReportDay> Days, FrontendReportTotals Totals,
    IReadOnlyList<FrontendLateCause> Causes, IReadOnlyList<FrontendLateDepartment> Departments, FrontendIncidentReport Incidents);
public sealed record FrontendReportDay(string Date, string Label, string Dow, bool Today, bool Sample, int Tasks, int Deliv, int Bat, int Fb, int Adj, int AdjB,
    FrontendPlanComparison Plans, double? Completion, double? AvgMin, int Dl, int Late, int IncN, int IncOpen);
public sealed record FrontendReportTotals(int Tasks, int Deliv, int Bat, int Fb, int Adj, int AdjB, FrontendPlanComparison Plans, double? Completion, double? AvgMin,
    int Dl, int Late, double? Ontime, double? FbRate, double? AdjRate, int IncN, int IncOpen);
/// <summary>The plans against the same missions one after the other (base…): seconds until the last robot is back, weighted late minutes, metres.</summary>
public sealed record FrontendPlanComparison(int Duration, int BaseDuration, double? Saving, double Late, double BaseLate, double Distance, double BaseDistance);
public sealed record FrontendLateCause(string Key, string Label, string Hint, int Count);
public sealed record FrontendLateDepartment(string Code, string Label, int N, int Late, double? Rate, string Cause, string CauseLabel);
public sealed record FrontendIncidentReport(int Op, int Auto, double? AvgOp, double? MaxOp, IReadOnlyList<FrontendOperatorIncidents> ByOperator,
    IReadOnlyList<FrontendIncidentType> ByType);
public sealed record FrontendOperatorIncidents(string Name, int N, double Avg, double Max);
public sealed record FrontendIncidentType(string Type, string Label, int N, double Avg);

/// <summary>SC-23 Hiệu suất robot (pgPerf): robotStats per robot and fleetStats.</summary>
public sealed record FrontendPerformance(string Floor, IReadOnlyList<FrontendRobotPerformance> Robots, FrontendFleetPerformance Fleet, int Retired);
public sealed record FrontendRobotPerformance(string Id, string Type, string TypeName, string Floor, int? Score, int Done, int ByHuman, int Failed, int DlN, int LateN,
    double? Completion, double? Ontime, double? Avail, double Dist, int Trips, int Incs, int IncsOpen);
public sealed record FrontendFleetPerformance(int? Score, int ScoredN, int Count, int Done, int ByHuman, int Failed, int DlN, int LateN, double? Completion, double? Ontime,
    double? Avail);

/// <summary>SC-22: a released plan with the missions it sent (the open row of the history).</summary>
public sealed record FrontendPlanTask(string Id, string DestName, string Priority, string? RobotId, IReadOnlyList<FrontendRobotChip> Chips);

public static class FrontendReportMapper
{
    // MORDER of engine.js: the fixed colour order of the charts.
    private static readonly string[] TypeOrder = ["MEDICINE_DELIVERY", "SUPPLY_DELIVERY", "WASTE_COLLECTION", "CORRIDOR_CLEANING", "SPECIMEN_TRANSPORT"];
    private static readonly string[] DayNames = ["CN", "T2", "T3", "T4", "T5", "T6", "T7"];
    private const string System = "Hệ thống";

    public static readonly IReadOnlyDictionary<string, (string Label, string Hint)> LateCauses = new Dictionary<string, (string, string)>
    {
        ["INCIDENT"] = ("Sự cố robot", "chuyến bị gián đoạn bởi sự cố"),
        ["WAIT_ROBOT"] = ("Chờ robot rảnh", "không có robot đúng loại rảnh để vào kế hoạch"),
        ["WAIT_PLAN"] = ("Chờ phát lệnh", "từ lúc nhập đến lúc phát lệnh lâu hơn thời gian giao"),
        ["TRANSIT"] = ("Đường giao dài, nhiều điểm dừng", "đã phát lệnh kịp nhưng chuyến chạy lâu")
    };

    public static string TypeColor(string type) => type switch
    {
        "MEDICINE_DELIVERY" => "var(--r-med)", "SUPPLY_DELIVERY" => "var(--r-sup)", "SPECIMEN_TRANSPORT" => "var(--r-spec)",
        "WASTE_COLLECTION" => "var(--r-waste)", "CORRIDOR_CLEANING" => "var(--r-clean)", _ => "var(--muted)"
    };

    public static FrontendDashboard ToFrontend(this DashboardOverview overview, int lowBattery, DateTime now)
    {
        var order = overview.Types.Select(type => type.Code).OrderBy(code => Array.IndexOf(TypeOrder, code) is var index and >= 0 ? index : TypeOrder.Length).ToList();
        var kinds = order.Where(code => overview.ByHour.Any(row => row.Done.GetValueOrDefault(code) > 0)).ToList();
        if (kinds.Count == 0) kinds.Add(TypeOrder[0]);
        var names = overview.Types.ToDictionary(type => type.Code, type => type.Name);
        var withDeadline = overview.DeadlineCount;
        return new FrontendDashboard(
            new FrontendDashboardKpi(overview.Total, overview.Done, overview.Failed, overview.Running, overview.Queued, withDeadline, overview.LateCount,
                withDeadline == 0 ? null : 1 - (double)overview.LateCount / withDeadline),
            overview.OpenIncidents.Select(incident => new FrontendDashboardIncident(incident.Code, IncidentRules.TypeName(incident.Type), incident.RobotCode,
                (long)Math.Max(0, (now - incident.CreatedAt).TotalSeconds))).ToList(),
            overview.IncidentsToday, overview.Overdue, lowBattery,
            kinds.Select(code => new FrontendChartSeries(code, names.GetValueOrDefault(code, code), TypeColor(code))).ToList(),
            overview.ByHour.Select(row => new FrontendHourRow(row.Hour, kinds.Select(code => row.Done.GetValueOrDefault(code)).ToList())).ToList(), overview.NowHour,
            overview.Jobs.ToDictionary(job => job.RobotCode, job => new FrontendRobotJob(job.Kind switch
            {
                TripKind.Waste => "Gom rác", TripKind.Clean => "Lau hành lang", _ => "Giao hàng"
            }, job.StopName)));
    }

    public static FrontendReport ToFrontend(this OperationsReport report, DateTime now)
    {
        var today = DateOnly.FromDateTime(VietnamTime.Local(now).DateTime);
        var totals = report.Totals;
        return new FrontendReport(report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 0,
            report.Days.Select(day => new FrontendReportDay(day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Label(day.Date), DayNames[(int)day.Date.DayOfWeek],
                day.Date == today, false, day.Tasks, day.Deliveries, day.Batches, day.Fallback, day.Adjustments, day.AdjustedBatches, day.Plans.ToFrontend(),
                day.Completion, day.AverageMinutes, day.DeadlineCount, day.LateCount, day.Incidents, day.IncidentsOpen)).ToList(),
            new FrontendReportTotals(totals.Tasks, totals.Deliveries, totals.Batches, totals.Fallback, totals.Adjustments, totals.AdjustedBatches,
                totals.Plans.ToFrontend(), totals.Completion, totals.AverageMinutes, totals.DeadlineCount, totals.LateCount, totals.OnTime, totals.FallbackRate,
                totals.AdjustedRate, totals.Incidents, totals.IncidentsOpen),
            report.Causes.OrderByDescending(cause => cause.Value).Select(cause => new FrontendLateCause(cause.Key, LateCauses[cause.Key].Label,
                LateCauses[cause.Key].Hint, cause.Value)).ToList(),
            report.Departments.Take(6).Select(ToFrontend).ToList(),
            new FrontendIncidentReport(report.Incidents.ByOperator, report.Incidents.Auto, report.Incidents.AverageSeconds, report.Incidents.MaxSeconds,
                report.Incidents.Operators.Select(item => new FrontendOperatorIncidents(item.Name, item.Count, item.AverageSeconds, item.MaxSeconds)).ToList(),
                report.Incidents.Types.Select(item => new FrontendIncidentType(item.Type, IncidentRules.TypeName(item.Type), item.Count, item.AverageSeconds)).ToList()));
    }

    private static FrontendPlanComparison ToFrontend(this PlanComparison plans) =>
        new(plans.Seconds, plans.BaselineSeconds, plans.TimeSaving, plans.Late, plans.BaselineLate, plans.Distance, plans.BaselineDistance);

    public static FrontendPerformance ToFrontend(this RobotPerformanceReport report, string? floor) => new(floor ?? "all",
        report.Robots.Select(robot => new FrontendRobotPerformance(robot.Code, robot.Type, robot.TypeName, robot.Floor, robot.Score, robot.Done, robot.ByHuman, robot.Failed,
            robot.DeadlineCount, robot.LateCount, robot.Completion, robot.OnTime, robot.Availability, robot.Distance, robot.Trips, robot.Incidents,
            robot.IncidentsOpen)).ToList(),
        new FrontendFleetPerformance(report.Fleet.Score, report.Fleet.Scored, report.Robots.Count, report.Fleet.Done, report.Fleet.ByHuman, report.Fleet.Failed, report.Fleet.DeadlineCount,
            report.Fleet.LateCount, report.Fleet.Completion, report.Fleet.OnTime, report.Fleet.Availability), report.Retired);

    public static object ToFrontend(this PlanBatchDetail detail) => new
    {
        batch = detail.Plan.ToFrontendBatch(),
        tasks = detail.Tasks.Select(task =>
        {
            var status = DatabaseNames.Of(task.Status);
            var (label, tone) = FrontendTaskContractMapper.Status(status);
            var chips = new List<FrontendRobotChip> { new(label, tone, false, status + (string.IsNullOrEmpty(task.FailNote) ? string.Empty : " · " + task.FailNote)) };
            if (task.Status == MissionStatus.DeliveryFailed && task.Onboard) chips.Add(new FrontendRobotChip("hàng còn trên robot", "warn", true));
            return new FrontendPlanTask(task.MissionCode, task.DestinationName ?? string.Empty, DatabaseNames.Of(task.Priority), task.RobotCode, chips);
        }).ToList()
    };

    /// <summary>One table by day, as Excel opens it: UTF-8 with BOM, comma, CRLF, numbers without thousands separator.</summary>
    public static byte[] ToCsv(this OperationsReport report)
    {
        var builder = new StringBuilder();
        foreach (var row in DayRows(report).Prepend(DayHeader)) builder.Append(string.Join(',', row.Select(Cell))).Append("\r\n");
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(builder.ToString())).ToArray();
    }

    public static byte[] ToXlsx(this OperationsReport report, string? floor, DateTime now)
    {
        using var workbook = new XLWorkbook();
        var totals = report.Totals;
        var summary = workbook.Worksheets.Add("Tổng hợp");
        summary.Cell(1, 1).Value = "Báo cáo vận hành RMMS";
        summary.Cell(1, 1).Style.Font.Bold = true;
        var top = report.Causes.OrderByDescending(cause => cause.Value).First();
        var department = report.Departments.FirstOrDefault();
        object?[][] rows =
        [
            ["Từ ngày", report.From.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)], ["Đến ngày", report.To.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)],
            ["Tầng", floor ?? "Tất cả"], ["Xuất lúc", VietnamTime.Local(now).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)], [],
            ["Tổng nhiệm vụ", totals.Tasks], ["Nhiệm vụ giao hàng", totals.Deliveries], ["Hoàn thành", Percent(totals.Completion)], ["Giao đúng hạn", Percent(totals.OnTime)],
            ["Thời gian giao TB (phút)", Round(totals.AverageMinutes)], [],
            ["1. Điều phối (dự kiến lúc phát lệnh, so với xếp tuần tự cùng số đơn)"], ["Thời gian chạy (phút)", Minutes(totals.Plans.Seconds)],
            ["Thời gian nếu xếp tuần tự (phút)", Minutes(totals.Plans.BaselineSeconds)], ["Xong sớm hơn (%)", Percent(totals.Plans.TimeSaving)],
            ["Phút trễ, nhân ưu tiên", totals.Plans.Late], ["Phút trễ nếu xếp tuần tự", totals.Plans.BaselineLate],
            ["Quãng đường (m)", totals.Plans.Distance], ["Quãng đường nếu xếp tuần tự (m)", totals.Plans.BaselineDistance],
            ["Số lô", totals.Batches], ["Lô dùng thuật toán dự phòng", totals.Fallback], ["Lô phải chỉnh tay", totals.AdjustedBatches], ["Số lần chỉnh tay", totals.Adjustments], [],
            ["2. Giao trễ"], ["Đơn có hạn đã giao", totals.DeadlineCount], ["Đơn giao trễ", totals.LateCount],
            ["Nguyên nhân chính", top.Value > 0 ? LateCauses[top.Key].Label : "—"], ["Khoa trễ nhiều nhất", department is null ? "—" : DepartmentLabel(department)],
            .. report.Causes.OrderByDescending(cause => cause.Value).Select(cause => new object?[] { "Trễ vì: " + LateCauses[cause.Key].Label, cause.Value }), [],
            ["3. Xử lý sự cố"], ["Sự cố", totals.Incidents], ["Đang mở", totals.IncidentsOpen], ["Do Operator xử lý", report.Incidents.ByOperator],
            ["Hệ thống tự đóng", report.Incidents.Auto], ["Thời gian xử lý TB (giây)", Round(report.Incidents.AverageSeconds)],
            ["Lâu nhất (giây)", Round(report.Incidents.MaxSeconds)]
        ];
        for (var index = 0; index < rows.Length; index++)
        {
            for (var column = 0; column < rows[index].Length; column++) Set(summary.Cell(index + 3, column + 1), rows[index][column]);
            if (rows[index] is [string title] && title[0] is >= '1' and <= '3') summary.Cell(index + 3, 1).Style.Font.Bold = true;
        }
        summary.Columns().AdjustToContents();

        Table(workbook.Worksheets.Add("Theo ngày"), DayRows(report).Prepend(DayHeader));
        Table(workbook.Worksheets.Add("Giao trễ theo khoa"), report.Departments.Select(item => new object?[]
        {
            DepartmentLabel(item), item.Delivered, item.Late, Percent((double)item.Late / item.Delivered), LateCauses[item.Cause].Label
        }).Prepend(["Khoa", "Đã giao", "Trễ", "Tỉ lệ trễ", "Nguyên nhân chính"]));
        Table(workbook.Worksheets.Add("Sự cố theo Operator"), report.Incidents.Operators.Select(item => new object?[]
        {
            item.Name, item.Count, Round(item.AverageSeconds), Round(item.MaxSeconds)
        }).Prepend(["Operator", "Đã xử lý", "Thời gian TB (giây)", "Lâu nhất (giây)"]));
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public static string DepartmentLabel(DepartmentLate department) => $"{department.Name} ({department.Floor})";

    private static FrontendLateDepartment ToFrontend(DepartmentLate department) => new(department.Code, DepartmentLabel(department), department.Delivered,
        department.Late, department.Delivered == 0 ? null : (double)department.Late / department.Delivered, department.Cause, LateCauses[department.Cause].Label);

    private static readonly object?[] DayHeader =
    [
        "Ngày", "Thứ", "Nhiệm vụ", "Giao hàng", "Hoàn thành (%)", "Thời gian giao TB (phút)", "Đơn có hạn đã giao", "Đơn giao trễ", "Đúng hạn (%)", "Số lô",
        "Lô dự phòng", "Số lần chỉnh tay", "Lô chỉnh tay", "Thời gian chạy (phút)", "Thời gian nếu xếp tuần tự (phút)", "Xong sớm hơn (%)", "Phút trễ dự kiến",
        "Phút trễ nếu xếp tuần tự", "Quãng đường (m)", "Quãng đường nếu xếp tuần tự (m)", "Sự cố", "Sự cố đang mở"
    ];

    private static IEnumerable<object?[]> DayRows(OperationsReport report) => report.Days.Select(day => new object?[]
    {
        day.Date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture), DayNames[(int)day.Date.DayOfWeek], day.Tasks, day.Deliveries, Percent(day.Completion),
        Round(day.AverageMinutes), day.DeadlineCount, day.LateCount, Percent(day.DeadlineCount == 0 ? null : 1 - (double)day.LateCount / day.DeadlineCount), day.Batches,
        day.Fallback, day.Adjustments, day.AdjustedBatches, Minutes(day.Plans.Seconds), Minutes(day.Plans.BaselineSeconds), Percent(day.Plans.TimeSaving), day.Plans.Late,
        day.Plans.BaselineLate, day.Plans.Distance, day.Plans.BaselineDistance, day.Incidents, day.IncidentsOpen
    });

    private static void Table(IXLWorksheet sheet, IEnumerable<object?[]> rows)
    {
        var index = 1;
        foreach (var row in rows)
        {
            for (var column = 0; column < row.Length; column++) Set(sheet.Cell(index, column + 1), row[column]);
            index++;
        }
        sheet.Row(1).Style.Font.Bold = true;
        sheet.SheetView.FreezeRows(1);
        sheet.Columns().AdjustToContents();
    }

    private static void Set(IXLCell cell, object? value) => cell.Value = value switch
    {
        null => Blank.Value, int number => number, double number => number, string text => text, _ => value.ToString()
    };

    private static double? Percent(double? ratio) => ratio is { } value ? Math.Round(value * 100, 1) : null;
    private static double Minutes(int seconds) => Math.Round(seconds / 60.0, 1);
    private static double? Round(double? value) => value is { } number ? Math.Round(number, 1) : null;
    private static string Label(DateOnly date) => date.ToString("dd'/'MM", CultureInfo.InvariantCulture);

    // Same guard as the activity log export: a text cell never starts a formula in Excel.
    private static string Cell(object? value) => value switch
    {
        null => string.Empty,
        double number => number.ToString(CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        _ => FrontendLogContractMapper.Cell(value.ToString()!)
    };
}
