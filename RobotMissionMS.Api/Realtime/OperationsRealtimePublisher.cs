using Microsoft.AspNetCore.SignalR;
namespace RobotMissionMS.Api.Realtime;
public interface IOperationsRealtimePublisher
{
    Task PublishAsync(string type, string? floor, object data, CancellationToken ct = default);

    /// <summary>passwordReset.requested: the list of reset requests changed. Sent to Administrators only.</summary>
    Task PublishResetRequestsChangedAsync();
}
public sealed class OperationsRealtimePublisher(IHubContext<OperationsHub> hub) : IOperationsRealtimePublisher
{
    public Task PublishAsync(string type, string? floor, object data, CancellationToken ct = default)
    {
        var item = new OperationsEvent(Guid.NewGuid(), DateTime.UtcNow, type, floor, data);
        return string.IsNullOrWhiteSpace(floor) ? hub.Clients.All.SendAsync(type, item, ct) : hub.Clients.Group(OperationsHub.Group(floor)).SendAsync(type, item, ct);
    }

    public Task PublishResetRequestsChangedAsync()
    {
        const string type = "passwordReset.requested";
        return hub.Clients.Group(OperationsHub.AdminGroup).SendAsync(type, new OperationsEvent(Guid.NewGuid(), DateTime.UtcNow, type, null, new { }));
    }
}
