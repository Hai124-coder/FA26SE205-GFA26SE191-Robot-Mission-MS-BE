using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// Writes the in-memory state: a telemetry row when the reported status changed (at most one per 30 seconds and robot), and the
/// Robots row on a status or connection change, otherwise at most every 30 seconds. An open charging session follows the status, and
/// a robot charging on its own gets one.
/// </summary>
public sealed class RobotStatePersistenceWorker(IServiceScopeFactory scopes, RobotLiveStore store, IOptions<MqttOptions> options,
    ILogger<RobotStatePersistenceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                foreach (var item in store.TakeDue()) await WriteAsync(item, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogError(exception, "Robot state could not be saved; it is tried again.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    /// <summary>One short transaction per robot, so the row lock is held only while that robot is written (docs/06 A13).</summary>
    private async Task WriteAsync(RobotPersistItem item, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var freed = false;
        string? floor = null;
        ChargingSessionStatus? before = null, after = null;
        await using (var transaction = await db.Database.BeginTransactionWithRetryAsync(ct))
        {
            if (await db.LockRobotAsync(item.RobotId, ct) is { } robot)
            {
                before = await ActiveSessionAsync(db, robot.Id, ct);
                floor = await db.Zones.AsNoTracking().Where(zone => zone.Id == robot.ZoneId).Select(zone => zone.Code).SingleAsync(ct);
                freed = await ApplyAsync(scope.ServiceProvider, db, robot, item, ct);
                await db.SaveChangesAsync(ct);
                after = await ActiveSessionAsync(db, robot.Id, ct);
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        store.MarkPersisted(item);
        if (before != after) await scope.ServiceProvider.GetRequiredService<RobotChangeNotifier>().ChangedAsync(item.RobotCode, null, "charging.changed");
        // Free, charging or back on the network: the floor may choose again.
        if ((freed || before != after || item.WriteTelemetry) && floor is not null) scope.ServiceProvider.GetRequiredService<IDispatchSignal>().Wake(floor);
    }

    private static Task<ChargingSessionStatus?> ActiveSessionAsync(RobotMissionDbContext db, Guid robotId, CancellationToken ct) =>
        db.ChargingSessions.AsNoTracking().Where(x => x.RobotId == robotId && (x.Status == ChargingSessionStatus.Queued || x.Status == ChargingSessionStatus.Charging))
            .Select(x => (ChargingSessionStatus?)x.Status).FirstOrDefaultAsync(ct);

    /// <summary>True when a charging session ended and the robot became free.</summary>
    private static async Task<bool> ApplyAsync(IServiceProvider services, RobotMissionDbContext db, Robot robot, RobotPersistItem item, CancellationToken ct)
    {
        robot.IsConnected = item.IsConnected;
        if (item.State is not { } state) return false;
        robot.LastHeartbeatAt = item.ReceivedAt;
        if (!state.IsSynced) return false; // until INIT is confirmed the database owns the battery
        robot.CurrentX = state.X;
        robot.CurrentY = state.Y;
        robot.Battery = state.Battery;
        if (item.IsConnected && state.Status == "IDLE" && robot.DecommissionedAt is null)
        {
            // A new robot suspended before its first state stays suspended once it connects.
            if (robot.AwaitingFirstConnection && robot.State == RobotState.Inactive && !await db.HasRobotWorkAsync(robot.Id, ct))
            {
                robot.AwaitingFirstConnection = false;
                robot.State = robot.SuspendRequestedAt is null ? RobotState.Available : RobotState.Inactive;
            }
            else if (robot.SuspendRequestedAt is not null)
                await db.SetRobotStateAfterWorkAsync(robot, ct);
        }
        // The robot charges at its station (after a trip, or sent with CHARGE) and reports CHARGING, then IDLE.
        var charging = services.GetRequiredService<IChargingSessionService>();
        var freed = item.IsConnected && await charging.FollowRobotAsync(robot.Id, state.Status, state.Battery, item.ReceivedAt, ct);
        // Charging without a session (back from a trip, or after INIT): the database follows, so the robot is not planned meanwhile.
        if (item.IsConnected && state.Status == "CHARGING" && robot.State == RobotState.Available)
            await charging.StartBySelfAsync(robot.Id, item.ReceivedAt, ct);
        if (item.WriteTelemetry)
            db.TelemetrySnapshots.Add(new TelemetrySnapshot
            {
                RobotId = robot.Id, State = robot.State, Timestamp = state.Timestamp.UtcDateTime, ReceivedAt = item.ReceivedAt,
                BatteryLevel = state.Battery, CoordX = state.X, CoordY = state.Y, HeadingRad = state.Theta, Speed = state.Speed,
                ReportedStatus = state.Status, OrderId = state.OrderId, NextNodeCode = state.NextNodeId, AtStopSeq = state.AtStopSeq
            });
        return freed;
    }
}
