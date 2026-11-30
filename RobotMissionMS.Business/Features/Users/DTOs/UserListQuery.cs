namespace RobotMissionMS.Business.Features.Users.DTOs;

/// <summary>The list is not paged: the screen shows every account (docs/06 6.3 #5).</summary>
public sealed class UserListQuery
{
    public string? Role { get; init; }

    public string? Floor { get; init; }

    public bool? Active { get; init; }
}
