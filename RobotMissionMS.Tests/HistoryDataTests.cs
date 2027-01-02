using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Reports.DTOs;
using RobotMissionMS.Business.Features.Reports.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.Seeder;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Sample data of the Seeder: the demo of the day (--demo) and the two weeks before it (--history).</summary>
[Collection("api")]
public sealed class HistoryDataTests(ApiFixture api) : IAsyncLifetime
{
    private static readonly string[] DailyWork =
    [
        "ActivityLogs", "AlertMissions", "AlertTimelineEntries", "Alerts", "BatchRows", "Batches", "ChargingSessions", "DispatchPlanStops", "DispatchPlanTasks", "DispatchPlanTrips", "DispatchPlans",
        "HospitalFiles", "Items", "MissionDeliveryAttempts", "MissionScheduleRuns", "MissionScheduleStops", "MissionSchedules", "MissionStatusHistory", "Missions", "PasswordResetRequests", "Requests",
        "TripStops", "Trips", "Users"
    ];
    private List<Guid> users = [];
    private List<Guid> items = [];

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        users = await api.DbAsync(db => db.Users.Select(user => user.Id).ToListAsync());
        items = await api.DbAsync(db => db.Items.Select(item => item.Id).ToListAsync());
        await api.DbAsync(db => new DemoDataSeeder(db).RunAsync());
    }

    public async Task DisposeAsync()
    {
        await api.ClearOperationsAsync();
        await api.DbAsync(async db =>
        {
            await db.PasswordResetRequests.Where(request => !users.Contains(request.UserId)).ExecuteDeleteAsync();
            await db.Users.Where(user => !users.Contains(user.Id)).ExecuteDeleteAsync();
            await db.Items.Where(item => !items.Contains(item.Id)).ExecuteDeleteAsync();
        });
    }

    [Fact]
    public async Task The_two_weeks_are_full_over_and_open_on_every_page()
    {
        var today = await api.DbAsync(OpenAsync);
        Assert.True(await api.DbAsync(db => new HistoryDataSeeder(db).RunAsync()));

        var rows = await api.DbAsync(CountsAsync);
        Assert.All(DailyWork, table => Assert.True(rows[table] >= 20, $"{table}: {rows[table]} rows"));
        Assert.False(await api.DbAsync(db => new HistoryDataSeeder(db).RunAsync()));
        Assert.Equal(rows, await api.DbAsync(CountsAsync));
        // The next robot that leaves gets a code the past has not used.
        Assert.False(await api.DbAsync(async db =>
        {
            var next = "L-" + (await db.Database.SqlQueryRaw<long>("SELECT nextval('public.\"PlanCode_seq\"'::regclass) AS \"Value\"").ToListAsync()).Single();
            return await db.DispatchPlans.AnyAsync(plan => plan.PlanCode == next);
        }));
        // Nothing of the past is still waiting, and no robot of the demo has moved.
        Assert.Equal(today, await api.DbAsync(OpenAsync));

        var supervisor = await api.LoginAsync("Supervisor1");
        var last = VietnamTime.Local(DateTime.UtcNow).Date.AddDays(-1);
        var period = $"from={last.AddDays(-13):yyyy-MM-dd}&to={last:yyyy-MM-dd}";
        var report = (await supervisor.GetAsync("/reports/operations?" + period)).Body!;
        Assert.Equal(14, report["days"]!.AsArray().Count(day => (int)day!["tasks"]! > 0 && (int)day["bat"]! > 0 && (int)day["incN"]! > 0));
        var plans = report["totals"]!["plans"]!;
        Assert.True((double)plans["avg"]! < (double)plans["baseAvg"]!, plans.ToJsonString());
        Assert.True((double)plans["late"]! <= (double)plans["baseLate"]!, plans.ToJsonString());

        foreach (var path in new[]
        {
            "/dashboard/overview", "/reports/robot-performance", $"/tasks?view=history&{period}", "/tasks/NV-0200", "/tasks/NV-0200/timeline", "/trips", "/plans?pageSize=50", "/plans/L-020",
            "/incidents?filter=all", "/incidents/SC-010", "/robots/MED-01/history", "/logs"
        })
        {
            var reply = await supervisor.GetAsync(path);
            Assert.True(reply.Status == 200, $"{path}: {reply.Status} {reply.Body}");
        }
        // The old timetable only owns the past rounds: the page shows the one of today.
        Assert.Equal(["LD-01", "LD-02", "LD-03", "LD-04", "LD-05"], (await supervisor.GetAsync("/schedules")).Body!["items"]!.AsArray().Select(item => item!["id"]!.ToString()).Order());
    }

    /// <summary>Run on another day of the week, the weekends fall on other stories.</summary>
    [Theory, InlineData(2), InlineData(5)]
    public async Task Every_cause_of_a_late_delivery_is_there_on_any_weekday(int daysAgo) => await api.DbAsync(async db =>
    {
        var now = DateTime.UtcNow.AddDays(-daysAgo);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await new HistoryDataSeeder(db, now).RunAsync();
        var last = DateOnly.FromDateTime(VietnamTime.Local(now).Date).AddDays(-1);
        var report = (await new SupervisorReportService(db).GetOperationsAsync(new OperationsReportQuery(last.AddDays(-13), last, null), now)).Response!;
        Assert.Equal(["INCIDENT", "TRANSIT", "WAIT_ROBOT"], report.Causes.Where(cause => cause.Value > 0).Select(cause => cause.Key).Order());
        Assert.InRange(report.Totals.OnTime!.Value, 0.9, 0.97);
        Assert.Equal((1, 0), (report.Totals.Completion, report.Totals.IncidentsOpen));
        await transaction.RollbackAsync();
    });

    private static async Task<List<string>> OpenAsync(RobotMissionDbContext db) =>
    [
        .. await db.Robots.OrderBy(robot => robot.RobotCode).Select(robot => robot.RobotCode + " " + robot.State + " " + robot.Battery).ToListAsync(),
        .. await db.Trips.Where(trip => trip.Status != TripStatus.Completed && trip.Status != TripStatus.Aborted).OrderBy(trip => trip.TripCode).Select(trip => trip.TripCode).ToListAsync(),
        .. await db.Missions.Where(mission => mission.Status != MissionStatus.Completed && mission.Status != MissionStatus.CompletedByHuman && mission.Status != MissionStatus.Cancelled)
            .OrderBy(mission => mission.MissionCode).Select(mission => mission.MissionCode).ToListAsync(),
        .. await db.Alerts.Where(alert => alert.Status != AlertStatus.Resolved).OrderBy(alert => alert.AlertCode).Select(alert => alert.AlertCode).ToListAsync(),
        .. await db.DispatchPlans.Where(plan => plan.Status == DispatchPlanStatus.Draft).OrderBy(plan => plan.PlanCode).Select(plan => plan.PlanCode).ToListAsync(),
        .. await db.MissionSchedules.Where(schedule => schedule.IsActive).OrderBy(schedule => schedule.ScheduleCode).Select(schedule => schedule.ScheduleCode).ToListAsync(),
        $"charging {await db.ChargingSessions.CountAsync(session => session.EndedAt == null)}", $"commands {await db.RobotCommandOutbox.CountAsync()}"
    ];

    private static async Task<Dictionary<string, int>> CountsAsync(RobotMissionDbContext db) => (await db.Database.SqlQueryRaw<string>("""
        SELECT t || '=' || (xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM public.%I', t), false, true, '')))[1]::text AS "Value"
        FROM (SELECT table_name AS t FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE') x
        """).ToListAsync()).Select(line => line.Split('=')).ToDictionary(parts => parts[0], parts => int.Parse(parts[1]));
}
