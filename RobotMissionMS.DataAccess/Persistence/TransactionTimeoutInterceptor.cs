using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RobotMissionMS.DataAccess.Persistence;

/// <summary>
/// Bounds every transaction on the server: a row-lock wait fails after <c>lockTimeout</c>, and a transaction whose client went
/// silent (lost connection) is ended after <c>idleTimeout</c>, so its locks are released without restarting the API. The server
/// also counts a network stall to the pooler as idle, so <c>idleTimeout</c> is well above such stalls (60 s, docs/06 3.13).
/// SET LOCAL is used because the Supabase pooler ignores startup options (docs/06 A13). It is also the first round trip of the
/// transaction, so its short timeout finds a dead pooled connection quickly (docs/06 3.11).
/// </summary>
public sealed class TransactionTimeoutInterceptor(TimeSpan lockTimeout, TimeSpan idleTimeout) : DbTransactionInterceptor
{
    private readonly string sql = $"SET LOCAL lock_timeout = {(int)lockTimeout.TotalMilliseconds}; "
        + $"SET LOCAL idle_in_transaction_session_timeout = {(int)idleTimeout.TotalMilliseconds}";

    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        using var command = Command(connection, result);
        command.ExecuteNonQuery();
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData,
        DbTransaction result, CancellationToken cancellationToken = default)
    {
        await using var command = Command(connection, result);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return result;
    }

    private DbCommand Command(DbConnection connection, DbTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 3;
        return command;
    }
}
