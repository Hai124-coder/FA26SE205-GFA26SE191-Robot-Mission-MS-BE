namespace RobotMissionMS.Business.Features.Auth.DTOs;

/// <summary>Note is cut to 120 characters.</summary>
public sealed class ForgotPasswordRequest
{
    public string? Username { get; init; }

    public string? Note { get; init; }
}
