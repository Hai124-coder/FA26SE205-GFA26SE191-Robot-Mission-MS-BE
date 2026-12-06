namespace RobotMissionMS.Business.Common;

/// <summary>
/// toast of engine.js for what the system does by itself (no request to answer): the corner notification of every user on the floor, or
/// of everyone without a floor. kind: "" | crit | draft | file. screen: the screen "Mở" opens, e.g. SC-16.
/// </summary>
public interface IToastPublisher
{
    Task ToastAsync(string? floor, string message, string kind = "", string? screen = null, CancellationToken cancellationToken = default);
}
