using RobotMissionMS.Business.Common;

namespace RobotMissionMS.Api.Realtime;

public sealed class OperationsToastPublisher(IOperationsRealtimePublisher publisher, ILogger<OperationsToastPublisher> logger) : IToastPublisher
{
    // The change is committed already: a toast that cannot be sent is only logged.
    public async Task ToastAsync(string? floor, string message, string kind = "", string? screen = null, CancellationToken cancellationToken = default)
    {
        try { await publisher.PublishAsync("toast", floor, new { message, kind, screen }, cancellationToken); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested) { logger.LogWarning(exception, "Toast could not be sent: {Message}", message); }
    }
}
