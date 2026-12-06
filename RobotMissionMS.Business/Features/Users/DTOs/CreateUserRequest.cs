namespace RobotMissionMS.Business.Features.Users.DTOs;

/// <summary>Checked by UserService, so that every rule has its own message.</summary>
public sealed class CreateUserRequest
{
    public string? Username { get; init; }

    public string? FullName { get; init; }

    public string? Email { get; init; }

    public string? Role { get; init; }

    public string? Floor { get; init; }
}
