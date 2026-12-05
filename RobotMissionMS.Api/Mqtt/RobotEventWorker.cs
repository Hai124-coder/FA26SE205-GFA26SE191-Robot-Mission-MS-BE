using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Incidents.DTOs;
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
    public IAsyncEnumerable<RobotEventMessage> ReadAllAsync(CancellationToken ct) => channel.Reader.ReadAllAsync(ct);
}

/// <summary>Applies robot events to compartments and trips, in the order they were received.</summary>
public sealed class RobotEventWorker(IServiceScopeFactory scopes, RobotEventQueue queue, RobotLiveStore store,
    IOptions<MqttOptions> options, ILogger<RobotEventWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try
        {
            await foreach (var item in queue.ReadAllAsync(stoppingToken))
                await ProcessWithRetryAsync(item, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ProcessWithRetryAsync(RobotEventMessage item, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ProcessAsync(item, ct);
                return;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                if (attempt == 3 || !IsTransient(exception))
                {
                    logger.LogError(exception, "Event {Type} of {RobotCode} could not be applied.", item.Type, item.RobotId);
                    return;
                }
            }
            await Task.Delay(300 * attempt, ct);
        }
    }

    private static bool IsTransient(Exception exception) =>
        exception is NpgsqlException { IsTransient: true } || exception is PostgresException { SqlState: "40001" or "40P01" }
        || exception.InnerException is { } inner && IsTransient(inner);

    private async Task ProcessAsync(RobotEventMessage item, CancellationToken ct)
    {
        if (store.Find(item.RobotId) is not { } view) return;
        var robot = view.Robot;
        if (item.Type == "COMMAND_DONE")
        {
            logger.LogInformation("{RobotCode} finished command {Command} {CommandId}.", item.RobotId, item.Command, item.CommandId);
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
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
                break;
            case "PICKUP_FAILED" or "DELIVERY_FAILED":
                if (trip is not null)
                {
                    // The rest of the pickup stop was loaded and continues.
                    foreach (var id in MissionIds(trip, item.TaskIds))
                        await ApplyAsync(trip, TripExecutionEventType.DeliveryFailed, item, ct, missionId: id);
                    if (item.Type == "PICKUP_FAILED") await ApplyAsync(trip, TripExecutionEventType.PickupCompleted, item, ct, item.StopSeq);
                    await ApplyAsync(trip, TripExecutionEventType.StopCompleted, item, ct, item.StopSeq);
                }
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                await OpenIncidentAsync(scope.ServiceProvider, db, robot.Id, robot.Floor, trip, item, ct);
                break;
            case "RETURNED":
                if (trip is not null && trip.TripStops.Count > 0
                    && trip.TripStops.All(stop => stop.Status is TripStopStatus.Done or TripStopStatus.Skipped))
                    await ApplyAsync(trip, TripExecutionEventType.Completed, item, ct);
                break;
            case "PICKUP_SHORT" or "NOT_RECEIVED" or "BATTERY_LOW" or "BATTERY_CRITICAL" or "RECOVERED":
                await LogAsync(scope.ServiceProvider, db, robot.Floor, item, ct);
                await OpenIncidentAsync(scope.ServiceProvider, db, robot.Id, robot.Floor, trip, item, ct);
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

    private async Task ApplyAsync(Trip trip, TripExecutionEventType type, RobotEventMessage item, CancellationToken ct,
        int? stop = null, Guid? missionId = null)
    {
        // Each step is one transaction with its own change tracker.
        await using var scope = scopes.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ITripExecutionService>()
            .ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, type, item.Timestamp, stop, missionId), ct);
        // A repeated event (MQTT QoS 1) or a sensor change away from the delivery point is not an error.
        if (!result.IsSuccess)
            logger.LogInformation("Trip {Trip}: {Type} from {Event} was not applied ({Error}).", trip.TripCode, type, item.Type, result.Error);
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

    /// <summary>Robot event → incident scenario of IncidentContract (giai đoạn 6). The robot sends NOT_RECEIVED first, then DELIVERY_FAILED: one incident.</summary>
    private static readonly IReadOnlyDictionary<string, string> IncidentScenarios = new Dictionary<string, string>
    {
        ["NOT_RECEIVED"] = "A1", ["DELIVERY_FAILED"] = "A1",
        ["PICKUP_SHORT"] = "A5", ["PICKUP_FAILED"] = "A5",
        ["BATTERY_LOW"] = "B6", ["BATTERY_CRITICAL"] = "B2"
    };

    /// <summary>
    /// Opens an incident for the Operator, once per robot, trip and scenario while it is not resolved
    /// (MQTT QoS 1 may repeat an event, and the robot reports the same problem twice).
    /// </summary>
    private async Task OpenIncidentAsync(IServiceProvider services, RobotMissionDbContext db, Guid robotId, string floor, Trip? trip, RobotEventMessage item, CancellationToken ct)
    {
        if (!IncidentScenarios.TryGetValue(item.Type, out var scenario)) return;
        var tripId = trip?.Id;
        if (await db.Alerts.AnyAsync(alert => alert.RobotId == robotId && alert.ScenarioCode == scenario && alert.TripId == tripId
                && alert.Status != AlertStatus.Resolved, ct)) return;
        var zoneId = await db.Zones.Where(zone => zone.Code == floor).Select(zone => (Guid?)zone.Id).SingleOrDefaultAsync(ct);
        var missions = trip is null ? [] : MissionIds(trip, item.TaskIds);
        var result = await services.GetRequiredService<IIncidentCommandService>().CreateAsync(null, new CreateIncidentRequest
        {
            ScenarioCode = scenario, Message = Text(item), ZoneId = zoneId, RobotId = robotId, TripId = tripId,
            MissionId = missions.Count > 0 ? missions[0] : null, AffectedMissionIds = missions
        }, ct);
        if (!result.IsSuccess) logger.LogWarning("Incident {Scenario} for {RobotCode} was not created ({Error}).", scenario, item.RobotId, result.Error);
    }

    private static string Text(RobotEventMessage item)
    {
        var tasks = string.Join(", ", item.TaskIds ?? []);
        return item.Type switch
        {
            "PICKUP_SHORT" => $"{item.RobotId}: điểm lấy chưa xếp đủ hàng {tasks}",
            "NOT_RECEIVED" => $"{item.RobotId}: khoa chưa lấy hàng {tasks}",
            "PICKUP_FAILED" => $"{item.RobotId}: hết giờ chờ ở điểm lấy, robot đi tiếp, thiếu {tasks}",
            "DELIVERY_FAILED" => $"{item.RobotId}: hết giờ chờ khoa lấy hàng, robot đi tiếp, còn {tasks}",
            "BATTERY_LOW" => $"{item.RobotId}: pin yếu {item.Battery}%",
            "BATTERY_CRITICAL" => $"{item.RobotId}: hết pin giữa đường ({item.Battery}%), đang dừng chờ người",
            _ => $"{item.RobotId}: đã xử lý sự cố {item.Error}"
        };
    }

    private static async Task LogAsync(IServiceProvider services, RobotMissionDbContext db, string floor, RobotEventMessage item, CancellationToken ct)
    {
        var at = item.Timestamp.UtcDateTime;
        var target = $"Robot:{item.RobotId}";
        var text = Text(item);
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
