using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.Incidents;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Robots.Services;

/// <summary>
/// stops[] of an order (contracts/mqtt.md 1). The robot counts the waits at a stop and the backend gives the seconds: PICKUP waits
/// Pickup.LoadingSeconds, then for the Operator without end (A5); DELIVER waits the mission type's WaitTimeoutSec (A1), then A1_GRACE,
/// and leaves DepartDelaySec after the compartments are empty when nobody pressed the button (A2).
/// </summary>
public sealed class RobotOrderStops
{
    public const int DefaultDepartSeconds = 15;
    private const string PickupKey = "Pickup.LoadingSeconds";
    private readonly int pickupSeconds;
    private readonly IReadOnlyDictionary<Guid, (int Wait, int Depart)> types;

    private RobotOrderStops(int pickupSeconds, IReadOnlyDictionary<Guid, (int Wait, int Depart)> types) => (this.pickupSeconds, this.types) = (pickupSeconds, types);

    public static async Task<RobotOrderStops> LoadAsync(RobotMissionDbContext db, CancellationToken ct)
    {
        var text = await db.SystemSettings.AsNoTracking().Where(setting => setting.Key == PickupKey).Select(setting => setting.Value).SingleOrDefaultAsync(ct);
        var types = await db.MissionTypes.AsNoTracking().ToDictionaryAsync(type => type.Id, type => (type.WaitTimeoutSec, type.DepartDelaySec), ct);
        return new RobotOrderStops(int.TryParse(text, out var seconds) && seconds > 0 ? seconds : 60, types);
    }

    public static string Action(TripStopAction action) => action switch
    {
        TripStopAction.Pickup => "PICKUP",
        TripStopAction.Drop => "DELIVER",
        TripStopAction.RoutePoint => "ROUTE_POINT",
        TripStopAction.Return => "RETURN",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public Dictionary<string, object> Stop(int seq, string nodeId, TripStopAction action, IReadOnlyCollection<Mission> missions)
    {
        var stop = new Dictionary<string, object>
        {
            ["seq"] = seq, ["nodeId"] = nodeId, ["action"] = Action(action), ["taskIds"] = missions.Select(mission => mission.MissionCode).ToList()
        };
        if (action == TripStopAction.Pickup) stop["timeoutSec"] = pickupSeconds;
        else if (action == TripStopAction.Drop && missions.Count > 0)
        {
            var timing = missions.Select(mission => types.TryGetValue(mission.MissionTypeId, out var type) ? type : (0, 0)).ToList();
            if (timing.Max(value => value.Item1) is > 0 and var wait) stop["timeoutSec"] = wait;
            stop["graceSec"] = IncidentRules.NotReceivedExtraSeconds;
            stop["departSec"] = timing.Max(value => value.Item2) is > 0 and var depart ? depart : DefaultDepartSeconds;
        }
        return stop;
    }
}
