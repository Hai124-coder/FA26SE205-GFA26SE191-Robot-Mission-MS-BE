namespace RobotMissionMS.Business.Features.Users.DTOs;

/// <summary>Checked by UserService. Floor is ignored unless the role is OPERATOR.</summary>
public sealed class UpdateUserRequest
{
    public string? FullName { get; init; }

    public string? Role { get; init; }

    public string? Floor { get; init; }
}
