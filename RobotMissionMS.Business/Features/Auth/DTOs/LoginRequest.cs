namespace RobotMissionMS.Business.Features.Auth.DTOs;

/// <summary>Missing values count as a wrong login.</summary>
public sealed class LoginRequest
{
    public string? Username { get; init; }

    public string? Password { get; init; }
}
