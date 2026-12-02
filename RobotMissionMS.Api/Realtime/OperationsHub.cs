using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Realtime;

[Authorize]
public sealed class OperationsHub(UserConnections connections, RobotMissionDbContext db) : Hub
{
    public async Task JoinFloor(string floorCode)
    {
        var floor = floorCode?.Trim();
        if (string.IsNullOrWhiteSpace(floor)) throw new HubException("FLOOR_REQUIRED");
        var user = Context.User;
        if (user?.IsInRole("OPERATOR") == true && !string.Equals(user.FindFirst("rmms:floor")?.Value, floor, StringComparison.OrdinalIgnoreCase)) throw new HubException("FLOOR_FORBIDDEN");
        if (user?.IsInRole("OPERATOR") != true && user?.IsInRole("SUPERVISOR") != true && user?.IsInRole("ADMIN") != true) throw new HubException("FLOOR_FORBIDDEN");
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(floor));
    }
    public override async Task OnConnectedAsync()
    {
        if (!Guid.TryParse(Context.User?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var userId))
        {
            Context.Abort();
            return;
        }
        connections.Add(userId, Context);
        // The account may have been locked between authentication and the line above.
        if (!await db.Users.AsNoTracking().AnyAsync(user => user.Id == userId && user.IsActive && user.DeletedAt == null, Context.ConnectionAborted))
        {
            Context.Abort();
            return;
        }
        if (Context.User?.IsInRole("ADMIN") == true) await Groups.AddToGroupAsync(Context.ConnectionId, AdminGroup);
        await base.OnConnectedAsync();
    }
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
    internal const string AdminGroup = "role:ADMIN";
    internal static string Group(string floor) => $"floor:{floor.Trim().ToUpperInvariant()}";
}
