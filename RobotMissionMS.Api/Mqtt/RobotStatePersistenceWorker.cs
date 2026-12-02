using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// Writes the in-memory state: a telemetry row when the reported status changed (at most one per 30 seconds and robot), and the
/// Robots row on a status or connection change, otherwise at most every 30 seconds. An open charging session follows the status.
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
                var due = store.TakeDue();
                if (due.Count > 0) await WriteAsync(due, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogError(exception, "Robot state could not be saved; it is tried again.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task WriteAsync(IReadOnlyList<RobotPersistItem> due, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ids = due.Select(item => item.RobotId).ToArray();
        var robots = await db.Robots.FromSqlInterpolated($"SELECT * FROM public.\"Robots\" WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE")
            .ToDictionaryAsync(robot => robot.Id, ct);
        var charging = scope.ServiceProvider.GetRequiredService<IChargingSessionService>();
        var freed = new List<Guid>();
        foreach (var item in due)
        {
            if (!robots.TryGetValue(item.RobotId, out var robot)) continue;
            robot.IsConnected = item.IsConnected;
            if (item.State is not { } state) continue;
            robot.LastHeartbeatAt = item.ReceivedAt;
            if (!state.IsSynced) continue; // until INIT is confirmed the database owns the battery
            robot.CurrentX = state.X;
            robot.CurrentY = state.Y;
            robot.Battery = state.Battery;
            if (item.IsConnected && state.Status == "IDLE" && robot.DecommissionedAt is null)
            {
                if (robot.SuspendRequestedAt is not null)
                    await db.SetRobotStateAfterWorkAsync(robot, ct);
                else if (robot.AwaitingFirstConnection && robot.State == RobotState.Inactive && !await db.HasRobotWorkAsync(robot.Id, ct))
                {
                    robot.AwaitingFirstConnection = false;
                    robot.State = RobotState.Available;
                }
            }
            // A11: there is no charge command; the robot charges at its station on its own and reports CHARGING, then IDLE.
            if (item.IsConnected && await charging.FollowRobotAsync(robot.Id, state.Status, state.Battery, item.ReceivedAt, ct)) freed.Add(robot.Id);
            if (item.WriteTelemetry)
                db.TelemetrySnapshots.Add(new TelemetrySnapshot
                {
                    RobotId = robot.Id, State = robot.State, Timestamp = state.Timestamp.UtcDateTime, ReceivedAt = item.ReceivedAt,
                    BatteryLevel = state.Battery, CoordX = state.X, CoordY = state.Y, HeadingRad = state.Theta, Speed = state.Speed,
                    ReportedStatus = state.Status, OrderId = state.OrderId, NextNodeCode = state.NextNodeId, AtStopSeq = state.AtStopSeq
                });
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        foreach (var item in due) store.MarkPersisted(item);
        var plans = scope.ServiceProvider.GetRequiredService<IPlanCommandService>();
        foreach (var robotId in freed) await plans.AutoDraftAsync(robotId, ct);
    }
}
