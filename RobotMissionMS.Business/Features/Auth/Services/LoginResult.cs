using RobotMissionMS.Business.Features.Auth.DTOs;

namespace RobotMissionMS.Business.Features.Auth.Services;

public enum LoginError
{
    InvalidCredentials,
    AccountInactive
}

/// <summary>
/// Expected login outcomes, independent of HTTP. Infrastructure failures and
/// cancellation propagate to the caller. Never log the response's tokens.
/// </summary>
public sealed class LoginResult
{
    private LoginResult(AuthResponse? response, LoginError? error, bool resetRequestCancelled = false)
    {
        ResetRequestCancelled = resetRequestCancelled;
        Response = response;
        Error = error;
    }

    public bool IsSuccess => Response is not null;
    public AuthResponse? Response { get; }
    public LoginError? Error { get; }

    /// <summary>An open password reset request was closed because the user signed in.</summary>
    public bool ResetRequestCancelled { get; }

    internal static LoginResult Success(AuthResponse response, bool resetRequestCancelled) => new(response, null, resetRequestCancelled);
    internal static LoginResult Failure(LoginError error) => new(null, error);
}
