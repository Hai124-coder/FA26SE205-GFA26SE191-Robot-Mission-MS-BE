using System.Data;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL;

namespace RobotMissionMS.DataAccess.Persistence;

/// <summary>
/// Retries a statement, a SaveChanges or the start of a transaction when the connection was lost, e.g. a pooled connection the
/// pooler had already closed, and drops the other idle connections of the pool. Work inside an open transaction is not retried:
/// it cannot be replayed safely (docs/06 3.11); <see cref="DatabaseTransactions.RunWithRetryAsync{T}"/> runs a whole one again.
/// 25P03: through the Supabase pooler the server's FATAL message reaches the client (docs/06 3.13).
/// </summary>
public sealed class DatabaseRetryStrategy(ExecutionStrategyDependencies dependencies)
    : NpgsqlRetryingExecutionStrategy(dependencies, 2, TimeSpan.FromMilliseconds(500), null)
{
    public override TResult Execute<TState, TResult>(TState state, Func<DbContext, TState, TResult> operation,
        Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded) =>
        InTransaction ? operation(Dependencies.CurrentContext.Context, state) : base.Execute(state, operation, verifySucceeded);

    public override Task<TResult> ExecuteAsync<TState, TResult>(TState state, Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
        Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded, CancellationToken cancellationToken = default) =>
        InTransaction ? operation(Dependencies.CurrentContext.Context, state, cancellationToken) : base.ExecuteAsync(state, operation, verifySucceeded, cancellationToken);

    protected override bool ShouldRetryOn(Exception? exception)
    {
        if (exception is null || !IsConnectionFailure(exception)) return false;
        if (Dependencies.CurrentContext.Context.Database.GetDbConnection() is NpgsqlConnection connection) NpgsqlConnection.ClearPool(connection);
        return true;
    }

    private bool InTransaction => Dependencies.CurrentContext.Context.Database.CurrentTransaction is not null;

    public static bool IsConnectionFailure(Exception exception) => exception switch
    {
        PostgresException postgres => postgres.SqlState.StartsWith("08", StringComparison.Ordinal) || postgres.SqlState is "25P03" or "57P01" or "57P02" or "57P03" or "57P05",
        NpgsqlException { InnerException: IOException or SocketException or TimeoutException } => true,
        _ => exception.InnerException is { } inner && IsConnectionFailure(inner)
    };

    /// <summary>
    /// PostgreSQL ended the transaction because another one worked at the same time. 23505 is the same thing when both added the row the
    /// database allows once (PostgreSQL manual, 13.5).
    /// </summary>
    public static bool IsConflict(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation }
        || exception.InnerException is { } inner && IsConflict(inner);
}

public static class DatabaseTransactions
{
    private const int ConflictAttempts = 6;
    private const string GaveUp = "RMMS.ConflictAttemptsUsed";

    /// <summary>
    /// Runs a unit that opens and commits its own SERIALIZABLE transaction, and runs it again on fresh data when PostgreSQL ended that
    /// transaction because of another one, e.g. two floors planning at the same moment. Nothing of an ended transaction is left behind,
    /// so any unit may be repeated. What a unit does after its commit are units of their own: when one of them gives up, the unit before it
    /// is already saved and is not repeated. Inside a transaction of the caller it runs once: the caller repeats the whole.
    /// </summary>
    public static async Task<T> RetryOnConflictAsync<T>(this DbContext db, Func<Task<T>> unit, CancellationToken cancellationToken = default)
    {
        if (db.Database.CurrentTransaction is not null) return await unit();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await unit();
            }
            catch (Exception exception) when (DatabaseRetryStrategy.IsConflict(exception) && !exception.Data.Contains(GaveUp))
            {
                if (attempt == ConflictAttempts)
                {
                    exception.Data[GaveUp] = true;
                    throw;
                }
            }
            db.ChangeTracker.Clear();
            // A random pause, so that two units that met do not meet again.
            await Task.Delay(Random.Shared.Next(10, 40 * attempt), cancellationToken);
        }
    }

    public static Task RetryOnConflictAsync(this DbContext db, Func<Task> unit, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(async () =>
        {
            await unit();
            return true;
        }, cancellationToken);

    /// <summary>
    /// <see cref="RetryOnConflictAsync{T}"/>, and once more on a new connection when the connection was lost, e.g.
    /// the server ended the session after a network stall (25P03, docs/06 3.13). Only for a unit a second run cannot repeat: it works
    /// on a row it locks and changes. Inside a transaction of the caller it runs once.
    /// </summary>
    public static async Task<T> RunWithRetryAsync<T>(this DbContext db, Func<Task<T>> unit, CancellationToken cancellationToken = default)
    {
        if (db.Database.CurrentTransaction is not null) return await unit();
        try
        {
            return await db.RetryOnConflictAsync(unit, cancellationToken);
        }
        catch (Exception exception) when (DatabaseRetryStrategy.IsConnectionFailure(exception))
        {
            db.ChangeTracker.Clear();
            await db.Database.CloseConnectionAsync();
            if (db.Database.GetDbConnection() is NpgsqlConnection connection) NpgsqlConnection.ClearPool(connection);
            return await db.RetryOnConflictAsync(unit, cancellationToken);
        }
    }

    /// <summary>
    /// BEGIN and its first round trip (<see cref="TransactionTimeoutInterceptor"/>) run under the execution strategy, so a dead pooled
    /// connection is replaced before any work of the transaction is done.
    /// </summary>
    public static Task<IDbContextTransaction> BeginTransactionWithRetryAsync(this DatabaseFacade database, CancellationToken cancellationToken = default) =>
        database.BeginTransactionWithRetryAsync(IsolationLevel.Unspecified, cancellationToken);

    public static Task<IDbContextTransaction> BeginTransactionWithRetryAsync(this DatabaseFacade database, IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default) =>
        database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            try
            {
                return await database.BeginTransactionAsync(isolationLevel, ct);
            }
            catch
            {
                await database.CloseConnectionAsync();
                throw;
            }
        }, cancellationToken);
}
