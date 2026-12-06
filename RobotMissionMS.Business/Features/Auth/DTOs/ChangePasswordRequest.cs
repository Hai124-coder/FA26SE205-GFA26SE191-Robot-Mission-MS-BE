namespace RobotMissionMS.Business.Features.Auth.DTOs;

/// <summary>Checked by PasswordPolicy, so that every rule has its own message.</summary>
public sealed class ChangePasswordRequest
{
    public string? CurrentPassword { get; init; }

    public string? NewPassword { get; init; }
}
