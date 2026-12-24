using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

public sealed class RobotEventQueue
{
    private readonly Channel<RobotEventMessage> channel = Channel.CreateUnbounded<RobotEventMessage>(new() { SingleReader = true });
    public void Enqueue(RobotEventMessage item) => channel.Writer.TryWrite(item);
    public ChannelReader<RobotEventMessage> Reader => channel.Reader;
}

/// <summary>
/// Applies robot events to compartments and trips, in the order each robot sent them. When the database cannot take an event
/// (connection lost, row lock held) it is retried on a fresh connection; after that the event is kept, with the later events
/// of the same robot behind it, and tried again every few seconds instead of being dropped (docs/06 A13).
/// </summary>
public sealed class RobotEventWorker(IServiceScopeFactory scopes, RobotEventQueue queue, RobotLiveStore store, NpgsqlDataSource dataSource,
    IOptions<MqttOptions> options, ILogger<RobotEventWorker> logger) : BackgroundService
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
    private static readonly TimeSpan KeptRetry = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, Queue<RobotEventMessage>> kept = new(StringComparer.Ordinal);
    private DateTime keptRetryAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try
        {
            while (true)
            {
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    if (kept.Count > 0) wait.CancelAfter(KeptRetry);
                    try { if (!await queue.Reader.WaitToReadAsync(wait.Token)) return; }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                }
                while (queue.Reader.TryRead(out var item))
                {
                    if (kept.TryGetValue(item.RobotId, out var waiting)) waiting.Enqueue(item);
                    else if (!await TryProcessAsync(item, Backoff.Length, stoppingToken)) Keep(item);
                }
                await RetryKeptAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Keep(RobotEventMessage item)
    {
        kept[item.RobotId] = new Queue<RobotEventMessage>([item]);
        keptRetryAt = DateTime.UtcNow + KeptRetry;
        logger.LogWarning("Event {Type} of {RobotCode} is kept until the database answers; later events of the robot wait behind it.",
            item.Type, item.RobotId);
    }

    private async Task RetryKeptAsync(CancellationToken ct)
    {
        if (kept.Count == 0 || DateTime.UtcNow < keptRetryAt) return;
        foreach (var (robot, waiting) in kept.ToList())
        {
            while (waiting.TryPeek(out var item) && await TryProcessAsync(item, 0, ct)) waiting.Dequeue();
            if (waiting.Count > 0) continue;
            kept.Remove(robot);
            logger.LogInformation("Kept events of {RobotCode} are applied.", robot);
        }
        keptRetryAt = DateTime.UtcNow + KeptRetry;
    }

    /// <summary>False when the database stayed unavailable. An error that a retry cannot fix is logged and the event dropped.</summary>
    private async Task<bool> TryProcessAsync(RobotEventMessage item, int retries, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await ProcessAsync(item, ct);
                return true;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                if (!IsTransient(exception))
                {
                    logger.LogError(exception, "Event {Type} of {RobotCode} could not be applied.", item.Type, item.RobotId);
                    return true;
                }
                // A broken connection may leave other dead ones in the pool: the next attempt opens a new one.
                if (!IsLockConflict(exception))
                {
                    await using var connection = dataSource.CreateConnection();
                    NpgsqlConnection.ClearPool(connection);
                }
                if (attempt >= retries)
                {
                    if (retries > 0) logger.LogWarning(exception, "Event {Type} of {RobotCode} failed {Count} times.", item.Type, item.RobotId, attempt + 1);
                    return false;
                }
            }
            await Task.Delay(Backoff[attempt], ct);
        }
    }

    /// <summary>COMMAND_DONE: the outbox row of this robot is delivered (contracts/mqtt.md 2e). INIT is sent outside the outbox.</summary>
    private async Task ConfirmCommandAsync(Guid robotId, RobotEventMessage item, CancellationToken ct)
    {
        if (!Guid.TryParse(item.CommandId, out var commandId)) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var now = DateTime.UtcNow;
        var rows = await db.RobotCommandOutbox.Where(command => command.Id == commandId && command.RobotId == robotId && command.Status != RobotCommandOutboxStatus.Delivered)
            .ExecuteUpdateAsync(set => set.SetProperty(command => command.Status, RobotCommandOutboxStatus.Delivered).SetProperty(command => command.DeliveredAt, now)
                .SetProperty(command => command.LockedBy, (string?)null).SetProperty(command => command.LockedUntil, (DateTime?)null).SetProperty(command => command.UpdatedAt, now), ct);
        logger.LogDebug("{RobotCode} confirmed {Command} {CommandId} ({Rows} outbox row).", item.RobotId, item.Command, item.CommandId, rows);
    }

    private static bool IsTransient(Exception exception) => exception switch
    {
        PostgresException postgres => postgres.IsTransient || postgres.SqlState.StartsWith("08", StringComparison.Ordinal)
            || postgres.SqlState is "40001" or "40P01" or "55P03" or "25P03" or "57014" or "57P01" or "57P02" or "57P03",
        NpgsqlException { IsTransient: true } or TimeoutException or IOException => true,
        _ => exception.InnerException is { } inner && IsTransient(inner)
    };

    private static bool IsLockConflict(Exception exception) =>
        exception is PostgresException { SqlState: "40001" or "40P01" or "55P03" } || exception.InnerException is { } inner && IsLockConflict(inner);

    private async Task ProcessAsync(RobotEventMessage item, CancellationToken ct)
    {
        if (store.Find(item.RobotId) is not { } view)
        {
            logger.LogWarning("Event {Type} of {RobotCode} is dropped: this robot is not in the system.", item.Type, item.RobotId);
            return;
        }
        var robot = view.Robot;
        if (item.Type == "COMMAND_DONE")
        {
            await ConfirmCommandAsync(robot.Id, item, ct);
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        if (item.Type == "RECONNECTED")
        {
            await scope.ServiceProvider.GetRequiredService<IIncidentCommandService>().RobotReconnectedAsync(robot.Id, ct);
            await scope.ServiceProvider.GetRequiredService<IClosedTripService>().RobotBackAsync(robot.Id, item.OrderId, (view.State?.Compartments ?? [])
                .Where(slot => slot.Occupied && slot.TaskId is not null).DistinctBy(slot => slot.TaskId).ToDictionary(slot => slot.TaskId!, slot => slot.Slot), ct);
            return;
        }
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var detector = new RobotIncidentDetector(scope.ServiceProvider, db, robot);
        // Orders sent by hand (send_order.py) have no trip: compartments are still recorded, trips are left alone.
        var trip = await FindTripAsync(db, robot.Id, item, ct);
        switch (item.Type)
        {
            case "STARTED":
                if (trip is not null) await ApplyAsync(trip, TripExecutionEventType.Started, item, ct);
                break;
            case "ARRIVED":
                if (trip is not null) await ApplyAsync(trip, TripExecutionEventType.Arrived, item, ct, item.StopSeq);
                break;
            case "SLOT" when item is { Slot: { } slot, Occupied: { } occupied }:
                await SaveSlotAsync(db, robot.Id, robot.Slots, slot, occupied, item, trip, ct);
                if (!occupied && trip is not null && item.TaskId is not null) await CompleteDeliveredAsync(trip, [item.TaskId], item, ct);
                break;
            case "STOP_DONE" when trip is not null:
                await StopDoneAsync(trip, item, view, ct);
                await detector.StopDoneAsync(trip, item, ct);
                break;
            // Delivered while it was offline, and its trip was closed meanwhile.
            case "STOP_DONE" when item is { OrderId: { } order, By: "SENSOR", Action: "DELIVER", TaskIds: { Count: > 0 } delivered }:
                await scope.ServiceProvider.GetRequiredService<IClosedTripService>().DeliveredAsync(robot.Id, order, delivered, item.Timestamp.UtcDateTime, ct);
                break;
            case "PICKUP_FAILED" or "DELIVERY_FAILED":
                if (trip is not null)
                {
                    // A5 like goPartial: the missions not loaded go back to the queue. A robot without its incident keeps the old rule.
                    var partial = item.Type == "PICKUP_FAILED" && (await detector.PickupAbandonedAsync(ct)).Count > 0;
                    if (item.Type == "DELIVERY_FAILED") await detector.GraceOverAsync(ct);
                    if (!partial)
                        foreach (var id in MissionIds(trip, item.TaskIds))
                            await ApplyAsync(trip, TripExecutionEventType.DeliveryFailed, item, ct, missionId: id);
                    // The rest of the pickup stop was loaded and continues.
                    if (item.Type == "PICKUP_FAILED") await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, item, ct, item.StopSeq);
                    await ApplyAsync(trip, TripExecutionEventType.StopCompleted, item, ct, item.StopSeq);
                }
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                break;
            case "RETURNED" when trip is not null:
                await EndTripAsync(trip, item, ct);
                break;
            case "STALLED" when trip is not null:
                if (!await EndTripAsync(trip, item, ct)) await detector.StalledAsync(trip, ct);
                break;
            case "NOT_RECEIVED" when trip is not null:
                await detector.NotReceivedAsync(trip, item, ct);
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                break;
            case "PICKUP_SHORT" when trip is not null:
                await detector.PickupShortAsync(trip, item, ct);
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                break;
            case "BATTERY_LOW":
                await detector.BatteryLowAsync(trip, item, ct);
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                break;
            case "BATTERY_CRITICAL":
                await detector.BatteryCriticalAsync(item, ct);
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                break;
            case "RECOVERED":
                if (item.Error == "OBSTACLE") await detector.ClearedAsync(item, ct);
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                break;
            case "FAULTED":
                await detector.FaultedAsync(item, ct);
                break;
            case "RESTARTED" when trip is not null:
                // Everything was handed over and only the way home was left: nothing is lost, the trip ends.
                if (trip.Missions.Any(mission => mission.OnboardSince is not null) || !await EndTripAsync(trip, item, ct)) await detector.RestartedAsync(trip, ct);
                break;
            case "PICKUP_SHORT" or "NOT_RECEIVED":
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                break;
        }
    }

    private static async Task<Trip?> FindTripAsync(RobotMissionDbContext db, Guid robotId, RobotEventMessage item, CancellationToken ct)
    {
        if (item.OrderId is null && item.Type != "RETURNED") return null;
        return await db.Trips.AsNoTracking().Include(x => x.TripStops).Include(x => x.Missions)
            .Where(x => x.RobotId == robotId && (x.Status == TripStatus.Dispatched || x.Status == TripStatus.InProgress)
                && (item.OrderId == null || x.TripCode == item.OrderId))
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
    }

    /// <summary>The robot is free again: its trip ends when no stop is left. False when the trip stays open.</summary>
    private async Task<bool> EndTripAsync(Trip trip, RobotEventMessage item, CancellationToken ct)
    {
        var open = trip.TripStops.Where(stop => stop.Status is not (TripStopStatus.Done or TripStopStatus.Skipped)).ToList();
        if (trip.TripStops.Count == 0 || open.Count > 1 || open.Count == 1 && open[0].Action != TripStopAction.Return) return false;
        // A robot that went home without the RETURN stop (order sent by hand, older controller): the stop is skipped.
        if (open.Count == 1) await ApplyAsync(trip, TripExecutionEventType.ReturnSkipped, item, ct, open[0].Seq);
        return await ApplyAsync(trip, TripExecutionEventType.Completed, item, ct, reportedStatus: item.Status);
    }

    private async Task StopDoneAsync(Trip trip, RobotEventMessage item, RobotLiveView view, CancellationToken ct)
    {
        var stop = trip.TripStops.SingleOrDefault(x => x.Seq == item.StopSeq);
        if (stop is null || stop.Status == TripStopStatus.Done) return;
        if (stop.Action == TripStopAction.Pickup)
            await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, item, ct, item.StopSeq);
        else
            await ApplyAsync(trip, TripExecutionEventType.Arrived, item, ct, item.StopSeq);
        if (stop.Action == TripStopAction.Drop)
        {
            // SENSOR: every compartment was measured empty. OPERATOR: cargo the sensor still sees was not delivered.
            var taskIds = item.TaskIds ?? [];
            var left = item.By == "OPERATOR"
                ? (view.State?.Compartments ?? []).Where(x => x.Occupied && x.TaskId is not null && taskIds.Contains(x.TaskId)).Select(x => x.TaskId!).ToList()
                : [];
            await CompleteDeliveredAsync(trip, taskIds.Except(left).ToList(), item, ct);
            foreach (var id in MissionIds(trip, left))
                await ApplyAsync(trip, TripExecutionEventType.DeliveryFailed, item, ct, missionId: id);
        }
        await ApplyAsync(trip, TripExecutionEventType.StopCompleted, item, ct, item.StopSeq);
    }

    private async Task CompleteDeliveredAsync(Trip trip, IReadOnlyList<string> taskIds, RobotEventMessage item, CancellationToken ct)
    {
        foreach (var id in MissionIds(trip, taskIds))
            await ApplyAsync(trip, TripExecutionEventType.CompartmentEmpty, item, ct, missionId: id);
    }

    private static List<Guid> MissionIds(Trip trip, IReadOnlyList<string>? codes) =>
        trip.Missions.Where(x => codes?.Contains(x.MissionCode) == true).Select(x => x.Id).ToList();

    private async Task<bool> ApplyAsync(Trip trip, TripExecutionEventType type, RobotEventMessage item, CancellationToken ct,
        int? stop = null, Guid? missionId = null, string? reportedStatus = null)
    {
        // Each step is one transaction with its own change tracker.
        await using var scope = scopes.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ITripExecutionService>()
            .ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, item.Timestamp, stop, missionId, reportedStatus), ct);
        // A repeated event (MQTT QoS 1) or a sensor change away from the delivery point is not an error.
        if (!result.IsSuccess)
            logger.LogInformation("Trip {Trip}: {Type} from {Event} was not applied ({Error}).", trip.TripCode, type, item.Type, result.Error);
        return result.IsSuccess;
    }

    private static async Task SaveSlotAsync(RobotMissionDbContext db, Guid robotId, int slots, int slot, bool occupied,
        RobotEventMessage item, Trip? trip, CancellationToken ct)
    {
        if (slot < 1 || slot > slots) return;
        var at = item.Timestamp.UtcDateTime;
        var row = await db.RobotCompartments.SingleOrDefaultAsync(x => x.RobotId == robotId && x.SlotNo == slot, ct);
        if (row is null) db.RobotCompartments.Add(row = new RobotCompartment { RobotId = robotId, SlotNo = slot });
        else if (row.UpdatedAt > at) return;
        row.SensorOccupied = occupied;
        row.State = occupied ? CompartmentState.Loaded : CompartmentState.Empty;
        row.MissionId = occupied ? trip?.Missions.FirstOrDefault(x => x.MissionCode == item.TaskId)?.Id : null;
        row.TripId = occupied ? trip?.Id : null;
        row.UpdatedAt = at;
        await db.SaveChangesAsync(ct);
    }

    private static async Task LogAsync(IServiceProvider services, RobotMissionDbContext db, string floor, RobotEventMessage item, CancellationToken ct)
    {
        var at = item.Timestamp.UtcDateTime;
        var target = $"Robot:{item.RobotId}";
        var tasks = string.Join(", ", item.TaskIds ?? []);
        var text = item.Type switch
        {
            "PICKUP_SHORT" => $"{item.RobotId}: điểm lấy chưa xếp đủ hàng {tasks}",
            "NOT_RECEIVED" => $"{item.RobotId}: khoa chưa lấy hàng {tasks}",
            "PICKUP_FAILED" => $"{item.RobotId}: hết giờ chờ ở điểm lấy, robot đi tiếp, thiếu {tasks}",
            "DELIVERY_FAILED" => $"{item.RobotId}: hết giờ chờ khoa lấy hàng, robot đi tiếp, còn {tasks}",
            "BATTERY_LOW" => $"{item.RobotId}: pin yếu {item.Battery}%",
            "BATTERY_CRITICAL" => $"{item.RobotId}: hết pin giữa đường ({item.Battery}%), đang dừng chờ người",
            _ => $"{item.RobotId}: đã xử lý sự cố {item.Error}"
        };
        db.ActivityLogs.Add(new ActivityLog
        {
            Timestamp = at, Action = "ROBOT_" + item.Type, TargetObject = target, DisplayText = text, EventKind = "info",
            ZoneId = await db.Zones.Where(x => x.Code == floor).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct)
        });
        await db.SaveChangesAsync(ct);
        await services.GetRequiredService<IActivityRealtimePublisher>()
            .PublishAsync(floor, new ActivityRealtimeEvent(at, "ROBOT_" + item.Type, target, null), ct);
    }
}
