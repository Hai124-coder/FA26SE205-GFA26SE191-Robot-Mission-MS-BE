using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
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
        _ when exception is DbUpdateConcurrencyException || DatabaseRetryStrategy.IsConflict(exception) => FrontendProblems.ConcurrentUpdate,
        _ when DatabaseRetryStrategy.IsConnectionFailure(exception) => FrontendProblems.DatabaseUnavailable,
        _ => FrontendProblems.InternalError
    };
}
