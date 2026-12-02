namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Tells the screens of a floor that its dispatch draft changed (made, edited, dropped or released).</summary>
public interface IPlanRealtimePublisher
{
    Task PublishDraftedAsync(string floor, CancellationToken cancellationToken = default);
}
