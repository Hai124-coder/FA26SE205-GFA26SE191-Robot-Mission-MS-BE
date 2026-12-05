using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RobotMissionMS.Tests;

/// <summary>
/// Holds the client back before a command inside a transaction, as a network stall to the pooler does (docs/06 3.13): the server
/// sees the session idle in transaction and ends it.
/// </summary>
public sealed class CommandStall : DbCommandInterceptor
{
    private string? text;
    private TimeSpan delay;
    private int left;

    public int Left => Math.Max(0, Volatile.Read(ref left));

    public void Arm(string commandText, TimeSpan wait, int times = 1) => (text, delay, left) = (commandText, wait, times);

    public void Reset() => left = 0;

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (command.Transaction is not null && text is not null && command.CommandText.Contains(text, StringComparison.Ordinal)
            && Interlocked.Decrement(ref left) >= 0)
            await Task.Delay(delay, cancellationToken);
        return result;
    }
}
