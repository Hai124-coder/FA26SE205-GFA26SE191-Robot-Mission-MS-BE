using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// Incidents raised and closed from what the robot reports (contracts/mqtt.md 2d). The robot counts the waits at a stop (A1, A1_GRACE,
/// A2, A5) and reports when they end; the backend only reacts. Sentences as raiseAlert(), raiseIncident() and closeInc() of engine.js.
/// </summary>
public sealed class RobotIncidentDetector(IServiceProvider services, RobotMissionDbContext db, RobotListItemResponse robot)
{
    private const int DefaultDepartSeconds = 15;
    private IIncidentCommandService Incidents => services.GetRequiredService<IIncidentCommandService>();

    /// <summary>A1: the department did not take the cargo in time; the robot now waits A1_GRACE for the Operator.</summary>
    public async Task NotReceivedAsync(Trip trip, RobotEventMessage item, CancellationToken ct)
    {
        var stop = trip.TripStops.SingleOrDefault(value => value.Seq == item.StopSeq);
        var missions = Missions(trip, item.TaskIds);
        if (stop is null || missions.Count == 0) return;
        var location = await db.Locations.AsNoTracking().SingleAsync(value => value.Id == stop.LocationId, ct);
        var waited = stop.ArrivedAt is { } arrived ? Math.Max(0, (int)(item.Timestamp.UtcDateTime - arrived).TotalSeconds) : 0;
        await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "NOT_RECEIVED", RobotId = robot.Id, Alert = true, Cargo = IncidentCargoState.Onboard, MissionIds = missions.Select(value => value.Id).ToList(),
            StopLocationCode = location.Code, Proposal = IncidentAction.GoOn, SkipIfOpen = true,
            Why = $"{location.Name} chưa lấy hàng sau {waited / 60}:{waited % 60:00}, cảm biến {Slots(missions)} vẫn còn hàng"
        }, ct);
    }

    /// <summary>A5: the pickup did not load every compartment in time; the robot waits for the Operator.</summary>
    public async Task PickupShortAsync(Trip trip, RobotEventMessage item, CancellationToken ct)
    {
        var missions = Missions(trip, item.TaskIds);
        if (missions.Count == 0) return;
        await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "PICKUP_SHORT", RobotId = robot.Id, Alert = true, Cargo = IncidentCargoState.Pickup, MissionIds = missions.Select(value => value.Id).ToList(),
            Proposal = IncidentAction.WaitMore, SkipIfOpen = true, Why = $"hết thời gian xếp hàng mà {Slots(missions)} chưa có hàng"
        }, ct);
    }

    /// <summary>The stop closed by the sensor: an open A1 or A5 closes by itself. A2: nobody pressed the button, the robot left on its own.</summary>
    public async Task StopDoneAsync(Trip trip, RobotEventMessage item, CancellationToken ct)
    {
        var stop = trip.TripStops.SingleOrDefault(value => value.Seq == item.StopSeq);
        // A skipped stop (GO_PARTIAL) is still on the route of the robot: its compartments are empty from the start.
        if (stop is null || item.By == "OPERATOR" || stop.Status == TripStopStatus.Skipped) return;
        if (stop.Action == TripStopAction.Drop)
        {
            await Incidents.CloseBySystemAsync(robot.Id, "NOT_RECEIVED", "Khoa đã lấy hàng, cảm biến báo ngăn trống", cancellationToken: ct);
            if (item.Button == false) await DepartedAsync(trip, stop, ct);
        }
        else if (stop.Action == TripStopAction.Pickup)
        {
            var name = await db.Locations.AsNoTracking().Where(value => value.Id == stop.LocationId).Select(value => value.Name).SingleAsync(ct);
            await Incidents.CloseBySystemAsync(robot.Id, "PICKUP_SHORT", $"{name} đã xếp đủ hàng, {robot.RobotCode} đi giao", cancellationToken: ct);
        }
    }

    /// <summary>DELIVERY_FAILED: A1_GRACE ran out on the robot without a choice of the Operator.</summary>
    public Task GraceOverAsync(CancellationToken ct) => Incidents.CloseBySystemAsync(robot.Id, "NOT_RECEIVED",
        $"Operator không phản hồi trong {IncidentWaitMinutes} phút, robot tự đi tiếp", cancellationToken: ct);

    public Task<IReadOnlyList<string>> PickupAbandonedAsync(CancellationToken ct) => Incidents.PickupAbandonedAsync(robot.Id, ct);

    /// <summary>B6: under 15 % on a trip the robot finishes it, then charges. Only when the robot has no other open incident.</summary>
    public async Task BatteryLowAsync(Trip? trip, RobotEventMessage item, CancellationToken ct)
    {
        if (trip is null || await db.Alerts.AnyAsync(alert => alert.RobotId == robot.Id && alert.Status != AlertStatus.Resolved, ct)) return;
        await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "LOW_BATTERY", RobotId = robot.Id, Alert = true, Proposal = IncidentAction.Notify, SkipIfOpen = true,
            Why = $"pin còn {item.Battery ?? robot.Battery}% khi đang chạy chuyến {trip.TripCode}; robot vẫn chạy nốt chuyến rồi về sạc"
        }, ct);
    }

    /// <summary>B6 under 10 %: the robot stopped where it is; handled like a broken robot (B1/B2).</summary>
    public async Task BatteryCriticalAsync(RobotEventMessage item, CancellationToken ct)
    {
        await Incidents.CloseBySystemAsync(robot.Id, "LOW_BATTERY", $"Pin xuống {item.Battery}%, robot dừng tại chỗ: chuyển thành sự cố", cancellationToken: ct);
        await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "LOW_BATTERY", RobotId = robot.Id, AsFault = true, RobotError = true, SkipIfOpen = true,
            Notes = [$"Pin dưới 10% ({item.Battery}%): robot dừng tại chỗ, xử lý như robot hỏng (B6 → B1/B2)"]
        }, ct);
    }

    /// <summary>The robot stopped with an error of its own: an obstacle it tries to clear itself (B3), anything else a fault (B1/B2).</summary>
    public Task FaultedAsync(RobotEventMessage item, CancellationToken ct) => RaiseAsync(item.Error == "OBSTACLE"
        ? new RaiseIncidentRequest { Type = "OBSTACLE", RobotId = robot.Id, SelfFixSucceeds = false, RobotStopped = true, SkipIfOpen = true }
        : new RaiseIncidentRequest { Type = "FAULT", RobotId = robot.Id, RobotError = true, SkipIfOpen = true, Notes = [$"Robot báo lỗi {item.Error}"] }, ct);

    /// <summary>The robot restarted on a trip and lost its order: handled like a broken robot (B1/B2), the Operator hands the trip over.</summary>
    public Task RestartedAsync(Trip trip, CancellationToken ct) => RaiseAsync(new RaiseIncidentRequest
    {
        Type = "FAULT", RobotId = robot.Id, RobotError = true, SkipIfOpen = true,
        Notes = [$"Robot khởi động lại giữa chuyến {trip.TripCode}, mất lệnh đang chạy: giao lại, đưa về hàng đợi hoặc người làm thay"]
    }, ct);

    /// <summary>
    /// The robot is free but its trip is not finished: messages got lost. The Operator looks where the cargo is and ends the trip (BR-25: a mission
    /// is never left in an unknown state). A trip whose order is still on its way is left to the outbox.
    /// </summary>
    public async Task StalledAsync(Trip trip, CancellationToken ct)
    {
        if (trip.Status == TripStatus.Dispatched && await db.RobotCommandOutbox.AnyAsync(row => row.TripId == trip.Id && row.CommandType == "DISPATCH_TRIP"
            && (row.Status == RobotCommandOutboxStatus.Pending || row.Status == RobotCommandOutboxStatus.Processing || row.Status == RobotCommandOutboxStatus.Sent), ct)) return;
        await RaiseAsync(new RaiseIncidentRequest
        {
            Type = "FAULT", RobotId = robot.Id, RobotError = true, SkipIfOpen = true, CargoUnsure = true,
            Notes = [$"{robot.RobotCode} báo đang rảnh nhưng chuyến {trip.TripCode} chưa xong: hệ thống bị thiếu tin từ robot. Xem hàng còn trong ngăn rồi chọn cách xử lý"]
        }, ct);
    }

    public Task ClearedAsync(RobotEventMessage item, CancellationToken ct) => Incidents.RobotClearedAsync(robot.Id, item.Error ?? "OBSTACLE", ct);

    private async Task DepartedAsync(Trip trip, TripStop stop, CancellationToken ct)
    {
        var location = await db.Locations.AsNoTracking().Where(value => value.Id == stop.LocationId).Select(value => new { value.Name, value.ZoneId }).SingleAsync(ct);
        var seconds = await db.Missions.AsNoTracking().Where(value => value.TripId == trip.Id && value.ToLocationId == stop.LocationId)
            .Select(value => (int?)value.MissionType.DepartDelaySec).MaxAsync(ct);
        var depart = seconds is > 0 ? seconds.Value : DefaultDepartSeconds;
        var at = DateTime.UtcNow;
        db.ActivityLogs.Add(new ActivityLog
        {
            Timestamp = at, Action = "TRIP_DEPARTED_WITHOUT_BUTTON", TargetObject = $"Trip:{trip.Id:D}", ZoneId = location.ZoneId, EventKind = "info",
            DisplayText = $"{robot.RobotCode} tại {location.Name}: ngăn đã trống nhưng không ai bấm nút, robot tự đi sau {depart} giây (A2)"
        });
        await db.SaveChangesAsync(ct);
        await services.GetRequiredService<IActivityRealtimePublisher>().PublishAsync(robot.Floor, new ActivityRealtimeEvent(at, "TRIP_DEPARTED_WITHOUT_BUTTON", $"Trip:{trip.Id:D}", null), ct);
    }

    private Task RaiseAsync(RaiseIncidentRequest request, CancellationToken ct) => Incidents.RaiseAsync(request, ct);

    private static List<Mission> Missions(Trip trip, IReadOnlyList<string>? codes) =>
        trip.Missions.Where(value => codes?.Contains(value.MissionCode) == true).OrderBy(value => value.SlotNo).ToList();

    private static string Slots(IEnumerable<Mission> missions) => string.Join(", ", missions.Select(value => $"ngăn {value.SlotNo}"));

    private static int IncidentWaitMinutes => Business.Features.Incidents.IncidentRules.NotReceivedExtraSeconds / 60;
}
