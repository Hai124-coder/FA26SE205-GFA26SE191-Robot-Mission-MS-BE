using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Errors;

/// <summary>Turns an unhandled exception into a ProblemDetails without its message. The middleware has already logged it.</summary>
public sealed class FrontendExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        await ToProblem(exception).WriteAsync(context);
        return true;
    }

    private static FrontendProblem ToProblem(Exception exception) => exception switch
    {
        BadHttpRequestException bad => FrontendProblems.Validation with { Status = bad.StatusCode },
        _ when IsConflict(exception) => FrontendProblems.ConcurrentUpdate,
        _ when DatabaseRetryStrategy.IsConnectionFailure(exception) => FrontendProblems.DatabaseUnavailable,
        _ => FrontendProblems.InternalError
    };

    private static bool IsConflict(Exception exception) =>
        exception is DbUpdateConcurrencyException or PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected
            or PostgresErrorCodes.UniqueViolation }
        || exception.InnerException is { } inner && IsConflict(inner);
}
