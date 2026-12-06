namespace RobotMissionMS.Business.Features.Users.Services;

/// <summary>Realtime connections opened by signed-in users.</summary>
public interface IUserConnections
{
    void CloseAll(Guid userId);
}
