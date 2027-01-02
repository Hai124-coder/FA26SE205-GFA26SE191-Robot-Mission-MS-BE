using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Phiên 7e: SC-20 to SC-23 of the Supervisor, counted like todayStats, repAgg and robotStats of engine.js.</summary>
[Collection("api")]
public sealed class SupervisorReportTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;
    private ApiClient supervisor = null!;
    private ApiClient admin = null!;
    private ApiClient otherFloor = null!;
    private DateTime now;
    private DateTime day;
    private string? operatorName;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
        supervisor = await api.LoginAsync("Supervisor1");
        admin = await api.AdminAsync();
        otherFloor = await api.LoginAsync("Operator2");
        api.Clock.SetLocal(12, 0);
        now = api.Clock.GetUtcNow().UtcDateTime;
        day = VietnamTime.StartOfDay(now);
    }

    public async Task DisposeAsync()
    {
        api.Clock.Offset = TimeSpan.Zero;
        if (operatorName is not null)
            await api.DbAsync(db => db.Users.Where(user => user.Username == "Operator1").ExecuteUpdateAsync(set => set.SetProperty(user => user.FullName, operatorName)));
    }

    [Fact]
    public async Task Only_the_supervisor_reads_the_dashboard_and_the_reports()
    {
        foreach (var path in new[] { "/dashboard/overview", "/reports/operations?from=2026-12-01&to=2026-12-06", "/reports/robot-performance",
                     "/reports/operations/export?from=2026-12-01&to=2026-12-06&format=csv" })
        {
            Assert.Equal(403, (await oper.GetAsync(path)).Status);
            Assert.Equal(403, (await admin.GetAsync(path)).Status);
        }
        Assert.Equal(200, (await supervisor.GetAsync("/dashboard/overview")).Status);
    }

    [Fact]
    public async Task The_dashboard_counts_the_day_with_five_minutes_of_grace()
    {
        await MissionAsync(At(11, 0), MissionStatus.Completed, At(11, 50), At(11, 50).AddSeconds(-30));
        await MissionAsync(At(11, 0), MissionStatus.Completed, At(11, 55), At(11, 48));
        var overdue = await MissionAsync(At(11, 0), MissionStatus.Pending, deadline: now.AddMinutes(-6));
        await MissionAsync(At(11, 0), MissionStatus.Pending, deadline: now.AddMinutes(-4));
        await MissionAsync(day.AddHours(-2), MissionStatus.Cancelled);
        var yesterday = await MissionAsync(day.AddHours(-3), MissionStatus.Rescheduled);
        var incident = await AlertAsync("DISCONNECTED", now.AddMinutes(-3), robot: "MED-01");
        await AlertAsync("FAULT", day.AddHours(-5), closedAt: day.AddHours(-4));

        var dashboard = (await supervisor.GetAsync("/dashboard/overview")).Body!;
        var kpi = dashboard["kpi"]!;
        Assert.Equal((5, 2, 0, 0, 3, 2, 1, 0.5), ((int)kpi["total"]!, (int)kpi["done"]!, (int)kpi["failed"]!, (int)kpi["run"]!, (int)kpi["queue"]!,
            (int)kpi["dlN"]!, (int)kpi["lateN"]!, (double)kpi["ontime"]!));
        Assert.Equal([overdue], dashboard["overdue"]!.AsArray().Select(code => code!.ToString()));
        Assert.DoesNotContain(yesterday, dashboard["overdue"]!.ToJsonString());
        var open = Assert.Single(dashboard["incidents"]!.AsArray())!;
        Assert.Equal((incident, "Mất kết nối", "MED-01"), (open["id"]!.ToString(), open["typeName"]!.ToString(), open["robot"]!.ToString()));
        Assert.InRange((long)open["openSeconds"]!, 175, 240);
        Assert.Equal((1, 20, 12), ((int)dashboard["incidentsToday"]!, (int)dashboard["lowBat"]!, (int)dashboard["nowHour"]!));
        Assert.Equal(["MEDICINE_DELIVERY"], dashboard["series"]!.AsArray().Select(series => series!["key"]!.ToString()));
        Assert.Equal(Enumerable.Range(6, 7), dashboard["byHour"]!.AsArray().Select(row => (int)row!["h"]!));
        Assert.Equal(2, (int)dashboard["byHour"]!.AsArray().Single(row => (int)row!["h"]! == 11)!["v"]![0]!);
        Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}-", dashboard.ToJsonString());
    }

    [Fact]
    public async Task The_chart_of_the_day_starts_earlier_when_something_was_delivered_at_night()
    {
        await MissionAsync(At(2, 0), MissionStatus.Completed, At(2, 10));
        var hours = (await supervisor.GetAsync("/dashboard/overview")).Body!["byHour"]!.AsArray();
        Assert.Equal(Enumerable.Range(2, 11), hours.Select(row => (int)row!["h"]!));
        Assert.Equal(1, (int)hours[0]!["v"]![0]!);
    }

    [Fact]
    public async Task The_report_groups_days_of_vietnam_and_names_one_cause_for_each_late_delivery()
    {
        var yesterday = DateOnly.FromDateTime(VietnamTime.Local(day.AddDays(-1)).DateTime);
        var today = yesterday.AddDays(1);
        await MissionAsync(day.AddMinutes(-30), MissionStatus.Completed, day.AddMinutes(-10));
        var deadline = At(10, 0);
        var incident = await MissionAsync(At(9, 0), MissionStatus.Completed, At(11, 0), deadline);
        await MissionAsync(At(9, 0), MissionStatus.Completed, At(11, 0), deadline, released: At(10, 50));
        await MissionAsync(At(9, 0), MissionStatus.Completed, At(11, 0), deadline, released: At(9, 5));
        await MissionAsync(At(9, 0), MissionStatus.DeliveryFailed, deadline: deadline);
        await PlanAsync(DispatchPlanStatus.Released, DispatchPlanSource.Ai, At(9, 5), 2, 300, 400, change: plan =>
            (plan.AverageDeliverySec, plan.BaselineAverageDeliverySec, plan.LateMinutes, plan.BaselineLateMinutes) = (600, 750, 1.5m, 4m));
        await PlanAsync(DispatchPlanStatus.Released, DispatchPlanSource.Fallback, At(10, 50), 0, 100, null);
        await PlanAsync(DispatchPlanStatus.Discarded, DispatchPlanSource.Ai, At(9, 1), 0, 50, 50);
        var account = await api.DbAsync(db => db.Users.AsNoTracking().SingleAsync(user => user.Username == "Operator1"));
        (var operatorId, operatorName) = (account.Id, account.FullName);
        await api.DbAsync(db => db.Users.Where(user => user.Id == operatorId).ExecuteUpdateAsync(set => set.SetProperty(user => user.FullName, "=Trần Mai")));
        await AlertAsync("FAULT", At(10, 0), closedAt: At(10, 2), by: operatorId, mission: incident);
        await AlertAsync("DISCONNECTED", At(10, 30), closedAt: At(10, 30).AddSeconds(10));
        await AlertAsync("LOW_BATTERY", At(11, 30));

        var reply = await supervisor.GetAsync($"/reports/operations?from={yesterday:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, reply.Status);
        var report = reply.Body!;
        var days = report["days"]!.AsArray();
        Assert.Equal([(yesterday.ToString("dd'/'MM"), false, 1), (today.ToString("dd'/'MM"), true, 4)],
            days.Select(item => (item!["label"]!.ToString(), (bool)item["today"]!, (int)item["tasks"]!)));
        var current = days[1]!;
        Assert.Equal((2, 1, 2, 1, 0.75, 3, 3, 3, 1), ((int)current["bat"]!, (int)current["fb"]!, (int)current["adj"]!, (int)current["adjB"]!,
            (double)current["completion"]!, (int)current["dl"]!, (int)current["late"]!, (int)current["incN"]!, (int)current["incOpen"]!));
        // The second plan was stored without the average: it is left out of the comparison.
        Assert.Equal("""{"n":1,"avg":600,"baseAvg":750,"saving":0.2,"late":1.5,"baseLate":4}""", Rounded(current["plans"]!));
        Assert.Equal(Rounded(current["plans"]!), Rounded(report["totals"]!["plans"]!));
        // Every delivery of today has an appointment: only the one of yesterday, 20 minutes after its request, tells the speed
        Assert.Null(current["avgMin"]);
        Assert.Equal((20.0, 20.0), ((double)days[0]!["avgMin"]!, (double)report["totals"]!["avgMin"]!));
        Assert.Equal(0, (int)report["sampleDays"]!);
        Assert.Equal(["INCIDENT", "WAIT_ROBOT", "TRANSIT"], report["causes"]!.AsArray().Select(cause => cause!["key"]!.ToString()));
        Assert.All(report["causes"]!.AsArray(), cause => Assert.Equal(1, (int)cause!["count"]!));
        var department = Assert.Single(report["departments"]!.AsArray())!;
        Assert.Equal((4, 3, "Sự cố robot"), ((int)department["n"]!, (int)department["late"]!, department["causeLabel"]!.ToString()));
        Assert.EndsWith("(F2)", department["label"]!.ToString());
        var incidents = report["incidents"]!;
        Assert.Equal((1, 1, 120.0), ((int)incidents["op"]!, (int)incidents["auto"]!, (double)incidents["avgOp"]!));
        Assert.Equal(("=Trần Mai", 1), (incidents["byOperator"]![0]!["name"]!.ToString(), (int)incidents["byOperator"]![0]!["n"]!));
        Assert.Equal("Robot báo lỗi", incidents["byType"]![0]!["label"]!.ToString());

        (await supervisor.GetAsync($"/reports/operations?from={today:yyyy-MM-dd}&to={yesterday:yyyy-MM-dd}"))
            .IsProblem(400, "REPORT_INVALID_QUERY", "Khoảng ngày của báo cáo không hợp lệ");
        (await supervisor.GetAsync("/reports/operations?to=2026-12-06")).IsProblem(400, "REPORT_INVALID_QUERY");
        (await supervisor.GetAsync($"/reports/operations?from={today.AddDays(-93):yyyy-MM-dd}&to={today:yyyy-MM-dd}"))
            .IsProblem(400, "REPORT_RANGE_TOO_LARGE", "Chỉ xem được báo cáo trong tối đa 93 ngày mỗi lần");
        (await supervisor.GetAsync($"/reports/operations?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}&floor=F9")).IsProblem(404, "NOT_FOUND");

        var query = $"from={yesterday:yyyy-MM-dd}&to={today:yyyy-MM-dd}";
        var csv = await supervisor.DownloadAsync($"/reports/operations/export?{query}&format=csv");
        Assert.Equal(Encoding.UTF8.GetPreamble(), csv[..3]);
        var text = Encoding.UTF8.GetString(csv[3..]);
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty));
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("\"Ngày\",\"Thứ\",\"Nhiệm vụ\"", lines[0]);
        Assert.All(lines, line => Assert.Equal(20, line.Split(',').Length));
        Assert.Contains(",10,12.5,20,1.5,4,", lines[2]);
        Assert.StartsWith($"\"{today:dd'/'MM'/'yyyy}\",", lines[2]);

        using var book = new XLWorkbook(new MemoryStream(await supervisor.DownloadAsync($"/reports/operations/export?{query}&format=xlsx")));
        Assert.Equal(["Tổng hợp", "Theo ngày", "Giao trễ theo khoa", "Sự cố theo Operator"], book.Worksheets.Select(sheet => sheet.Name));
        Assert.Equal(("Ngày", 3), (book.Worksheet("Theo ngày").Cell(1, 1).GetString(), book.Worksheet("Theo ngày").LastRowUsed()!.RowNumber()));
        var cell = book.Worksheet("Sự cố theo Operator").Cell(2, 1);
        Assert.Equal(("=Trần Mai", false), (cell.GetString(), cell.HasFormula));
        Assert.Equal(3.0, book.Worksheet("Giao trễ theo khoa").Cell(2, 3).GetDouble());
        (await supervisor.GetAsync($"/reports/operations/export?{query}&format=pdf")).IsProblem(400, "REPORT_FORMAT_INVALID", "Chỉ xuất được báo cáo dạng .csv hoặc .xlsx");
    }

    [Fact]
    public async Task Robot_performance_weighs_done_on_time_and_availability_and_leaves_out_suspended_time()
    {
        var robot = await api.DbAsync(db => db.Robots.SingleAsync(value => value.RobotCode == "MED-01"));
        var map = await api.DbAsync(db => db.MapVersions.Where(value => value.ZoneId == robot.ZoneId && value.Status == MapVersionStatus.Published).Select(value => value.Id).SingleAsync());
        await api.DbAsync(async db =>
        {
            await db.Robots.Where(value => value.Id == robot.Id).ExecuteUpdateAsync(set => set.SetProperty(value => value.CreatedAt, day.AddDays(-1)));
            await db.TelemetrySnapshots.Where(value => value.RobotId == robot.Id).ExecuteDeleteAsync();
            db.TelemetrySnapshots.AddRange(Telemetry(robot.Id, At(9, 0), "ERROR", RobotState.Error), Telemetry(robot.Id, At(9, 6), "IDLE", RobotState.Available));
            foreach (var (at, action) in new[] { (At(10, 0), "ROBOT_MAINTENANCE_ENTERED"), (At(10, 18), "ROBOT_BACK_IN_SERVICE"), (At(11, 0), "ROBOT_SUSPENDED"), (At(11, 30), "ROBOT_RESUMED") })
                db.ActivityLogs.Add(new ActivityLog { Timestamp = at, Action = action, TargetObject = "Robot:MED-01" });
            await db.SaveChangesAsync();
        });
        await AlertAsync("DISCONNECTED", At(8, 0), closedAt: At(8, 36), robot: "MED-01");
        var plan = await PlanAsync(DispatchPlanStatus.Released, DispatchPlanSource.Ai, At(7, 0), 0, 123, 150);
        var trip = await api.DbAsync(async db =>
        {
            db.DispatchPlanTrips.Add(new DispatchPlanTrip { Id = Guid.NewGuid(), PlanId = plan, RobotId = robot.Id, MapVersionId = map, Seq = 1, EstimatedDistanceM = 123 });
            var value = new Trip
            {
                Id = Guid.NewGuid(), ZoneId = robot.ZoneId, RobotId = robot.Id, MapVersionId = map, PlanId = plan, Kind = TripKind.Delivery, Status = TripStatus.Completed,
                CreatedAt = At(7, 0), DispatchedAt = At(7, 0), StartedAt = At(7, 1), CompletedAt = At(7, 40)
            };
            db.Trips.Add(value);
            await db.SaveChangesAsync();
            return value.Id;
        });
        await MissionAsync(At(7, 0), MissionStatus.Completed, At(7, 20), At(7, 30), trip: trip);
        await MissionAsync(At(7, 0), MissionStatus.Completed, At(7, 25), At(7, 10), trip: trip);
        await MissionAsync(At(7, 0), MissionStatus.CompletedByHuman, At(7, 30), trip: trip);
        await MissionAsync(At(7, 0), MissionStatus.DeliveryFailed, trip: trip);

        var reply = await supervisor.GetAsync("/reports/robot-performance");
        Assert.Equal(200, reply.Status);
        var body = reply.Body!;
        var row = body["robots"]!.AsArray().Single(item => item!["id"]!.ToString() == "MED-01")!;
        // People delivered one of the four orders: the hospital got it, but the robot did not bring it.
        Assert.Equal((2, 1, 1, 2, 1, 0.5, 0.5), ((int)row["done"]!, (int)row["byHuman"]!, (int)row["failed"]!, (int)row["dlN"]!, (int)row["lateN"]!, (double)row["completion"]!,
            (double)row["ontime"]!));
        Assert.Equal((123.0, 1, 1, 0), ((double)row["dist"]!, (int)row["trips"]!, (int)row["incs"]!, (int)row["incsOpen"]!));
        Assert.Equal(1 - 3600 / 19800.0, (double)row["avail"]!, 3);
        Assert.Equal(61, (int)row["score"]!);
        var idle = body["robots"]!.AsArray().First(item => item!["id"]!.ToString() != "MED-01")!;
        Assert.Null(idle["score"]);
        var fleet = body["fleet"]!;
        Assert.Equal((61, 1, 2, 1, 1), ((int)fleet["score"]!, (int)fleet["scoredN"]!, (int)fleet["done"]!, (int)fleet["byHuman"]!, (int)fleet["failed"]!));
        Assert.Equal(await api.DbAsync(db => db.Robots.CountAsync(value => value.DecommissionedAt != null)), (int)body["retired"]!);

        var today = await api.ServiceAsync<IRobotAdminService, RobotOverviewResponse?>(service => service.GetOverviewAsync("MED-01", true, api.Clock.GetUtcNow().UtcDateTime));
        Assert.Equal((61, 2, 1, 1), (today!.Today!.Score, today.Today.Done, today.Today.ByHuman, today.Today.Failed));
        // For the hospital all three orders arrived.
        Assert.Equal(3, (int)(await supervisor.GetAsync("/dashboard/overview")).Body!["kpi"]!["done"]!);

        var floor = (await supervisor.GetAsync("/reports/robot-performance?floor=F3")).Body!;
        Assert.Equal("F3", floor["floor"]!.ToString());
        Assert.All(floor["robots"]!.AsArray(), item => Assert.Equal("F3", item!["floor"]!.ToString()));
        (await supervisor.GetAsync("/reports/robot-performance?floor=F9")).IsProblem(404, "NOT_FOUND");
    }

    [Fact]
    public async Task A_released_plan_opens_by_its_code_with_the_missions_it_sent()
    {
        var created = await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "URGENT", note = "BS trực yêu cầu" });
        var code = created.Body!["tasks"]![0]!["id"]!.ToString();
        await api.DispatchAsync();
        var batch = (await oper.GetAsync("/plans")).Body!["items"]![0]!["id"]!.ToString();

        var reply = await supervisor.GetAsync($"/plans/{batch}");
        Assert.Equal(200, reply.Status);
        Assert.Equal((batch, VietnamTime.Local(DateTime.UtcNow).ToString("dd'/'MM")), (reply.Body!["batch"]!["id"]!.ToString(), reply.Body["batch"]!["date"]!.ToString()));
        var task = Assert.Single(reply.Body["tasks"]!.AsArray())!;
        Assert.Equal((code, "URGENT", "MED-01", "Đã giao robot", "accent"), (task["id"]!.ToString(), task["priority"]!.ToString(), task["robotId"]!.ToString(),
            task["chips"]![0]!["text"]!.ToString(), task["chips"]![0]!["tone"]!.ToString()));
        Assert.False(string.IsNullOrEmpty(task["destName"]!.ToString()));
        Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}-", reply.Body.ToJsonString());
        Assert.Equal(200, (await oper.GetAsync($"/plans/{batch}")).Status);
        (await otherFloor.GetAsync($"/plans/{batch}")).IsProblem(403, "FLOOR_FORBIDDEN");
        (await supervisor.GetAsync("/plans/L-999999")).IsProblem(404, "NOT_FOUND", "Không có lượt điều phối này");
        Assert.Equal(batch, (await supervisor.GetAsync("/plans")).Body!["items"]![0]!["id"]!.ToString());
    }

    private DateTime At(int hour, int minute) => day.AddHours(hour).AddMinutes(minute);

    private async Task<string> MissionAsync(DateTime created, MissionStatus status, DateTime? completed = null, DateTime? deadline = null, DateTime? released = null,
        Guid? trip = null)
    {
        var reply = await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" });
        Assert.Equal(201, reply.Status);
        var code = reply.Body!["tasks"]![0]!["id"]!.ToString();
        await api.DbAsync(async db =>
        {
            var mission = await db.Missions.SingleAsync(value => value.MissionCode == code);
            (mission.CreatedAt, mission.Status, mission.CompletedAt, mission.DeadlineAt, mission.TripId) = (created, status, completed, deadline, trip);
            if (status == MissionStatus.DeliveryFailed) mission.FailReason = MissionFailReason.NoRecipient;
            if (trip is not null) mission.SlotNo = await db.Missions.CountAsync(value => value.TripId == trip) + 1;
            if (released is not null)
                db.MissionDeliveryAttempts.Add(new MissionDeliveryAttempt { Id = Guid.NewGuid(), MissionId = mission.Id, AttemptNo = 1, ReleasedAt = released, CreatedAt = released.Value });
            await db.SaveChangesAsync();
        });
        return code;
    }

    /// <summary>The same JSON without the last digits of divisions and without trailing zeros.</summary>
    private static string Rounded(JsonNode node) => new JsonObject(node.AsObject().Select(pair =>
        KeyValuePair.Create<string, JsonNode?>(pair.Key, JsonValue.Create(Math.Round((double)pair.Value!, 6))))).ToJsonString();

    private Task<Guid> PlanAsync(DispatchPlanStatus status, DispatchPlanSource source, DateTime at, int edits, decimal distance, decimal? baseline, string? waiting = null,
        Action<DispatchPlan>? change = null) =>
        api.DbAsync(async db =>
        {
            var zone = await db.Zones.Where(value => value.Code == "F2").Select(value => value.Id).SingleAsync();
            var plan = new DispatchPlan
            {
                Id = Guid.NewGuid(), ZoneId = zone, Status = status, Source = source, CreatedAt = at, ReleasedAt = status == DispatchPlanStatus.Released ? at : null,
                DiscardedAt = status == DispatchPlanStatus.Discarded ? at : null, ManualEditCount = edits, EstimatedDistanceM = distance, BaselineDistanceM = baseline
            };
            change?.Invoke(plan);
            db.DispatchPlans.Add(plan);
            if (waiting is not null)
                db.DispatchPlanTasks.Add(new DispatchPlanTask
                {
                    Id = Guid.NewGuid(), PlanId = plan.Id, MissionId = await db.Missions.Where(value => value.MissionCode == waiting).Select(value => value.Id).SingleAsync(),
                    Status = DispatchPlanTaskStatus.Waiting, Priority = MissionPriority.Normal, WaitReason = "Không có robot rảnh"
                });
            await db.SaveChangesAsync();
            return plan.Id;
        });

    private Task<string> AlertAsync(string type, DateTime created, DateTime? closedAt = null, Guid? by = null, string? mission = null, string? robot = null) =>
        api.DbAsync(async db =>
        {
            var alert = new Alert
            {
                Id = Guid.NewGuid(), AlertType = type, Category = AlertCategory.Robot, Severity = AlertSeverity.Warning, Message = type, CreatedAt = created,
                ZoneId = await db.Zones.Where(value => value.Code == "F2").Select(value => value.Id).SingleAsync(),
                Status = closedAt is null ? AlertStatus.Open : AlertStatus.Resolved, ResolvedAt = by is null ? null : closedAt, ResolvedByUserId = by,
                AutoResolvedAt = by is null ? closedAt : null,
                MissionId = mission is null ? null : await db.Missions.Where(value => value.MissionCode == mission).Select(value => value.Id).SingleAsync(),
                RobotId = robot is null ? null : await db.Robots.Where(value => value.RobotCode == robot).Select(value => value.Id).SingleAsync()
            };
            db.Alerts.Add(alert);
            await db.SaveChangesAsync();
            return await db.Alerts.Where(value => value.Id == alert.Id).Select(value => value.AlertCode).SingleAsync();
        });

    private static TelemetrySnapshot Telemetry(Guid robot, DateTime at, string status, RobotState state) => new()
    {
        RobotId = robot, Timestamp = at, ReceivedAt = at, BatteryLevel = 80, ReportedStatus = status, State = state
    };
}
