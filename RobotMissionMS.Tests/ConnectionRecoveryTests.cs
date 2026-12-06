using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RobotMissionMS.DataAccess.Persistence;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>
/// docs/06 3.11 and 3.13: connections the pool still holds but the server (pooler) has already closed are replaced on first use,
/// so a web request neither fails nor waits. A transaction the server ended before COMMIT is run again once.
/// </summary>
[Collection("api")]
public sealed class ConnectionRecoveryTests(ApiFixture api)
{
    [Fact]
    public async Task Requests_after_the_server_closed_every_pooled_connection_succeed_quickly()
    {
        var oper = await api.LoginAsync("Operator1");
        Assert.Equal(200, (await oper.GetAsync("/robots")).Status);
        Assert.True(await CloseServerSessionsAsync() > 0);

        var clock = Stopwatch.StartNew();
        var login = await api.Client().PostAsync("/auth/login", new { username = "Operator1", password = ApiFixture.Password });
        Assert.Equal(200, login.Status);
        Assert.Equal(200, (await oper.GetAsync("/robots")).Status);
        Assert.Equal(200, (await oper.GetAsync("/tasks")).Status);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_transaction_started_on_a_closed_connection_gets_a_new_one()
    {
        await api.DbAsync(db => db.Robots.AnyAsync());
        Assert.True(await CloseServerSessionsAsync() > 0);

        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync();
        Assert.True(await db.Robots.AnyAsync());
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task A_connection_lost_inside_a_transaction_is_not_replayed()
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync();
        var pid = await db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        await AdminAsync($"SELECT pg_terminate_backend({pid})");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => db.Robots.AnyAsync());
        Assert.True(DatabaseRetryStrategy.IsConnectionFailure(error), error.ToString());
    }

    [Fact]
    public async Task A_plan_whose_session_the_server_ended_during_a_stall_is_made_on_a_new_connection()
    {
        var oper = await OperatorWithRequestAsync();
        // The client is held 5 s between FOR UPDATE of the floor and the next statement; the fixture's idle timeout is 4 s.
        api.Stall.Arm("\"SystemSettings\"", TimeSpan.FromSeconds(5));

        var created = await oper.PostAsync("/plans");

        Assert.Equal(201, created.Status);
        Assert.Equal(0, api.Stall.Left);
        Assert.Equal(1, await api.DbAsync(db => db.DispatchPlans.CountAsync(plan => plan.Status == DataAccess.Enums.DispatchPlanStatus.Draft)));
    }

    [Fact]
    public async Task A_release_whose_session_the_server_ended_during_a_stall_is_sent_once()
    {
        var oper = await OperatorWithRequestAsync();
        Assert.Equal(201, (await oper.PostAsync("/plans")).Status);
        // docs/06 3.11: the statement after locking the draft received 25P03.
        api.Stall.Arm("FROM \"Zones\"", TimeSpan.FromSeconds(5));

        var released = await oper.PostAsync("/plans/current/release");

        Assert.Equal(200, released.Status);
        Assert.Equal(0, api.Stall.Left);
        Assert.Equal(1, await api.DbAsync(db => db.Trips.CountAsync()));
        Assert.Equal(1, await api.DbAsync(db => db.RobotCommandOutbox.CountAsync(command => command.CommandType == "DISPATCH_TRIP")));
    }

    [Theory]
    [InlineData("25P03")] // idle_in_transaction_session_timeout: through the Supabase pooler the client reads this FATAL message
    [InlineData("57P05")] // idle_session_timeout
    [InlineData("57P01")]
    public void A_session_the_server_ended_counts_as_a_lost_connection(string sqlState)
    {
        var error = new PostgresException("terminating connection", "FATAL", "FATAL", sqlState);
        Assert.True(DatabaseRetryStrategy.IsConnectionFailure(new InvalidOperationException("query", error)));
    }

    private async Task<ApiClient> OperatorWithRequestAsync()
    {
        await api.ClearOperationsAsync();
        var oper = await api.LoginAsync("Operator1");
        Assert.Equal(201, (await oper.PostAsync("/requests", new { department = "F2-ICU", itemCode = "TH-NORA", quantity = "5", priority = "URGENT" })).Status);
        return oper;
    }

    [Fact]
    public void The_pool_drops_idle_connections_before_the_pooler_does()
    {
        var settings = new NpgsqlConnectionStringBuilder(api.Services.GetRequiredService<NpgsqlDataSource>().ConnectionString);
        Assert.Equal(DatabaseDataSource.IdleLifetimeSeconds, settings.ConnectionIdleLifetime);
        Assert.Equal(5, settings.Timeout);
        Assert.Equal(DatabaseDataSource.MaxPoolSize, settings.MaxPoolSize);
    }

    private async Task<int> CloseServerSessionsAsync()
    {
        var closed = await AdminAsync("""
            SELECT count(pg_terminate_backend(pid))::int FROM pg_stat_activity
            WHERE datname = current_database() AND backend_type = 'client backend' AND pid <> pg_backend_pid()
            """);
        NpgsqlConnection.ClearAllPools(); // only the tests' own admin connections; the API's data source keeps its dead ones
        return closed;
    }

    private async Task<int> AdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(api.AdminConnectionString + ";Pooling=false");
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync() is int value ? value : 0;
    }
}
