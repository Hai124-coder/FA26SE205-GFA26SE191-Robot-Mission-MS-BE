using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using RobotMissionMS.Business.Features.Users.Services;

namespace RobotMissionMS.Api.Realtime;

public sealed class UserConnections : IUserConnections
{
    private readonly ConcurrentDictionary<string, (Guid UserId, HubCallerContext Context)> connections = new();

    public void Add(Guid userId, HubCallerContext context) => connections[context.ConnectionId] = (userId, context);

    public void Remove(string connectionId) => connections.TryRemove(connectionId, out _);

    public void CloseAll(Guid userId)
    {
        foreach (var connection in connections.Values.Where(value => value.UserId == userId)) connection.Context.Abort();
    }
}
