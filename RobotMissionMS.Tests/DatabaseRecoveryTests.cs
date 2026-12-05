using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>
/// docs/06 A13: a transaction left open by a lost connection releases its row locks on its own (the fixture sets lock_timeout 2 s,
/// idle_in_transaction_session_timeout 4 s), and robot events are retried or kept instead of dropped. No restart is needed.
/// </summary>
[Collection("api")]
public sealed class DatabaseRecoveryTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_lost_connection_in_the_middle_of_a_trip_event_does_not_leave_the_trip_running()
    {
        var trip = await TripBackAtStationAsync();
        var robot = await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == trip.RobotId));

        // The session of the incident: it locked the robot row, then its client vanished without COMMIT or ROLLBACK.
        await using var scope = api.Services.CreateAsyncScope();
        var lost = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var transaction = await lost.Database.BeginTransactionAsync();
        Assert.Equal("4s", await SettingAsync(lost, "idle_in_transaction_session_timeout"));
        Assert.Equal("2s", await SettingAsync(lost, "lock_timeout"));
        await lost.LockRobotAsync(robot.Id, default);

        var (worker, queue) = await StartWorkerAsync();
        var clock = Stopwatch.StartNew();
        queue.Enqueue(new RobotEventMessage(robot.RobotCode, DateTimeOffset.UtcNow, "RETURNED", trip.TripCode));
        // The worker's own connection is dropped while it waits for the lock.
        var waiting = await WaitForAsync(() => AdminAsync<int?>("SELECT pid FROM pg_stat_activity WHERE wait_event_type = 'Lock' LIMIT 1"));
        await AdminAsync<bool?>($"SELECT pg_terminate_backend({waiting})");

        await WaitForAsync(async () => await StatusAsync(trip.Id) == TripStatus.Completed ? true : (bool?)null);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        Assert.Equal(RobotState.Available, (await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == robot.Id))).State);
        // The server ended the abandoned transaction itself.
        await Assert.ThrowsAnyAsync<Exception>(() => lost.Database.ExecuteSqlRawAsync("SELECT 1"));
        await worker.StopAsync(default);
        try { await transaction.DisposeAsync(); } catch (NpgsqlException) { }
    }

    [Fact]
    public async Task An_event_is_kept_while_the_database_cannot_take_it_and_the_later_events_wait_behind_it()
    {
        var trip = await TripBackAtStationAsync();
        var robot = await api.DbAsync(db => db.Robots.SingleAsync(value => value.Id == trip.RobotId));

        // A lock held longer than the worker retries (a session without the API's timeouts).
        await using var holder = new NpgsqlConnection(api.AdminConnectionString);
        await holder.OpenAsync();
        await using var held = await holder.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"SELECT 1 FROM public.\"Robots\" WHERE \"Id\" = '{robot.Id}' FOR UPDATE", holder, held))
            await command.ExecuteNonQueryAsync();

        var (worker, queue) = await StartWorkerAsync();
        var at = DateTimeOffset.UtcNow;
        queue.Enqueue(new RobotEventMessage(robot.RobotCode, at, "RETURNED", trip.TripCode));
        queue.Enqueue(new RobotEventMessage(robot.RobotCode, at.AddSeconds(1), "BATTERY_LOW", Battery: 14));
        await Task.Delay(TimeSpan.FromSeconds(14));
        Assert.Equal(TripStatus.InProgress, await StatusAsync(trip.Id));
        Assert.False(await BatteryLoggedAsync(), "a later event of the robot went ahead of the kept one");

        await held.RollbackAsync();
        await WaitForAsync(async () => await StatusAsync(trip.Id) == TripStatus.Completed && await BatteryLoggedAsync() ? true : (bool?)null);
        await worker.StopAsync(default);
    }

    private async Task<Trip> TripBackAtStationAsync()
    {
        Assert.Equal(201, (await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "NORMAL" })).Status);
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        Assert.Equal(200, (await oper.PostAsync("/plans/current/release")).Status);
        var trip = await api.DbAsync(db => db.Trips.Include(value => value.Missions).OrderByDescending(value => value.CreatedAt).FirstAsync());
        foreach (var (type, stop, mission) in new (TripExecutionEventType, int?, Guid?)[]
                 {
                     (TripExecutionEventType.Started, null, null), (TripExecutionEventType.PickupCompleted, 1, null), (TripExecutionEventType.StopCompleted, 1, null),
                     (TripExecutionEventType.Arrived, 2, null), (TripExecutionEventType.CompartmentEmpty, 2, trip.Missions.Single().Id),
                     (TripExecutionEventType.StopCompleted, 2, null)
                 })
            Assert.True((await api.ServiceAsync<ITripExecutionService, TripExecutionResult>(service =>
                service.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, DateTimeOffset.UtcNow, stop, mission)))).IsSuccess, type.ToString());
        return trip;
    }

    private async Task<(RobotEventWorker Worker, RobotEventQueue Queue)> StartWorkerAsync()
    {
        var store = new RobotLiveStore();
        store.SetRobots((await api.ServiceAsync<IRobotService, RobotListResult>(service => service.GetRobotsAsync(new RobotListQuery(), null))).Response!);
        var queue = new RobotEventQueue();
        var worker = new RobotEventWorker(api.Services.GetRequiredService<IServiceScopeFactory>(), queue, store,
            api.Services.GetRequiredService<NpgsqlDataSource>(), Options.Create(new MqttOptions { Enabled = true }), NullLogger<RobotEventWorker>.Instance);
        await worker.StartAsync(default);
        return (worker, queue);
    }

    private Task<TripStatus> StatusAsync(Guid tripId) => api.DbAsync(db => db.Trips.Where(value => value.Id == tripId).Select(value => value.Status).SingleAsync());

    private Task<bool> BatteryLoggedAsync() => api.DbAsync(db => db.ActivityLogs.AnyAsync(value => value.Action == "ROBOT_BATTERY_LOW"));

    private static async Task<string?> SettingAsync(RobotMissionDbContext db, string name) =>
        await db.Database.SqlQuery<string>($"SELECT current_setting({name}) AS \"Value\"").SingleAsync();

    private async Task<T?> AdminAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(api.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> probe, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            if (await probe() is { } value) return value;
            if (DateTime.UtcNow > until) throw new TimeoutException("Condition not reached in time.");
            await Task.Delay(100);
        }
    }
}
