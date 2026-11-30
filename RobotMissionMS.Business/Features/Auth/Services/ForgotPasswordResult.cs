namespace RobotMissionMS.Business.Features.Auth.Services;

/// <param name="CreatedCode">Code of the new request; null when none was created. Never return it to the caller.</param>
public sealed record ForgotPasswordResult(string? CreatedCode)
{
    public static ForgotPasswordResult Accepted(string? createdCode) => new(createdCode);
}
