using System.Data;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Incidents.Services;

public sealed class ClosedTripService(RobotMissionDbContext db, IIncidentCommandService incidents, TimeProvider? timeProvider = null, IPlanCommandService? plans = null,
    IMissionRealtimePublisher? missionRealtime = null, IActivityRealtimePublisher? activityRealtime = null) : IClosedTripService
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public Task DeliveredAsync(Guid robotId, string tripCode, IReadOnlyList<string> missionCodes, DateTime at, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => DeliveredOnceAsync(robotId, tripCode, missionCodes, at, cancellationToken), cancellationToken);

    private async Task DeliveredOnceAsync(Guid robotId, string tripCode, IReadOnlyList<string> missionCodes, DateTime at, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, cancellationToken);
        var trip = await db.Trips.AsNoTracking().Include(value => value.Robot).Include(value => value.Zone).SingleOrDefaultAsync(value => value.RobotId == robotId && value.TripCode == tripCode
            && value.Status != TripStatus.Dispatched && value.Status != TripStatus.InProgress, cancellationToken);
        if (trip is null) return;
        var missions = await db.Missions.Include(value => value.Trip!).ThenInclude(value => value.Robot).Where(value => missionCodes.Contains(value.MissionCode))
            .OrderBy(value => value.MissionCode).ToListAsync(cancellationToken);
        // Given up by the Operator, or waiting for another robot: the sensor of this one knows better.
        var done = missions.Where(value => IsWaiting(value) || value.Status == MissionStatus.DeliveryFailed && value.TripId == trip.Id).ToList();
        var again = missions.Where(value => TripCargo.IsOpen(value) && value.TripId != trip.Id).ToList();
        var waited = done.Where(IsWaiting).Select(value => value.Id).ToList();
        foreach (var mission in done)
        {
            var from = mission.Status;
            (mission.Status, mission.TripId, mission.CompletedAt, mission.OnboardSince) = (MissionStatus.Completed, trip.Id, at, null);
            (mission.StartedAt, mission.PickedUpAt, mission.FailReason, mission.FailNote) = (mission.StartedAt ?? at, mission.PickedUpAt ?? at, null, null);
            mission.Version++;
            db.MissionStatusHistories.Add(new MissionStatusHistory
            {
                Id = Guid.NewGuid(), MissionId = mission.Id, FromStatus = from, ToStatus = mission.Status, ChangedAt = at, Reason = "ROBOT_COMPARTMENT_EMPTY"
            });
        }
        var log = new ActivityLog
        {
            Timestamp = clock.GetUtcNow().UtcDateTime, Action = "MISSION_DELIVERED", TargetObject = $"Trip:{trip.Id:D}", ZoneId = trip.ZoneId, EventKind = "ok",
            DisplayText = $"{trip.Robot.RobotCode} đã giao {Codes(done)} trong lúc mất kết nối (cảm biến báo ngăn trống){(waited.Count > 0 ? ", đơn rời hàng chờ" : string.Empty)}"
        };
        if (done.Count > 0) db.ActivityLogs.Add(log);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var floor = trip.Zone.Code;
        if (done.Count > 0 && missionRealtime is not null)
        {
            foreach (var mission in done)
                await missionRealtime.PublishTaskUpdatedAsync(floor, new MissionRealtimeUpdate(mission.Id, DatabaseNames.Of(mission.Status), robotId, mission.SlotNo, "ROBOT_COMPARTMENT_EMPTY"), cancellationToken);
            await missionRealtime.PublishQueueChangedAsync(floor, await db.CountWaitingAsync(trip.ZoneId, cancellationToken), cancellationToken);
        }
        if (done.Count > 0 && activityRealtime is not null)
            await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(log.Timestamp, log.Action, log.TargetObject, null), cancellationToken);
        if (plans is not null)
            foreach (var id in waited) await plans.RefreshDraftAsync(null, floor, "Lập lại vì có đơn rời hàng chờ", id, cancellationToken);
        if (again.Count > 0)
            await WarnAsync(robotId, again, $"{trip.Robot.RobotCode} vẫn chạy chuyến {trip.TripCode} trong lúc mất kết nối và đã giao {Codes(again)}, "
                + $"trong khi {Robots(again)} đang chạy lại: báo kho và khoa để không giao hai lần", cancellationToken);
    }

    public async Task RobotBackAsync(Guid robotId, string? tripCode, IReadOnlyDictionary<string, int> loaded, CancellationToken cancellationToken = default)
    {
        if (tripCode is null && loaded.Count == 0) return;
        var trips = db.Trips.AsNoTracking().Include(value => value.Robot).Where(value => value.RobotId == robotId);
        if (await trips.AnyAsync(value => value.Status == TripStatus.Dispatched || value.Status == TripStatus.InProgress, cancellationToken)) return;
        // Without an order: the broker gave it the waiting CANCEL before it could report. What it carries is of its last trip.
        var trip = tripCode is null ? await trips.Where(value => value.DispatchedAt != null).OrderByDescending(value => value.DispatchedAt).FirstOrDefaultAsync(cancellationToken)
            : await trips.SingleOrDefaultAsync(value => value.TripCode == tripCode, cancellationToken);
        if (trip is null) return;
        // The robot still runs an order that is over. A CANCEL the outbox still repeats is enough.
        var now = clock.GetUtcNow().UtcDateTime;
        if (tripCode is not null && !await db.IsOnItsWayAsync(robotId, "CANCEL", now, cancellationToken))
        {
            db.RobotCommandOutbox.Add(RobotCommands.Create(trip.Robot, "CANCEL", now));
            await db.SaveChangesAsync(cancellationToken);
        }

        var codes = loaded.Keys.ToList();
        var missions = await db.Missions.AsNoTracking().Include(value => value.Trip!).ThenInclude(value => value.Robot).Where(value => codes.Contains(value.MissionCode))
            .OrderBy(value => value.MissionCode).ToListAsync(cancellationToken);
        var waiting = missions.Where(IsWaiting).ToList();
        // Nobody waits for it any more. Taken along by a person means out of this robot, unless the system never knew it was in there.
        var useless = missions.Where(value => !IsWaiting(value) && (value.TripId != trip.Id || value is { Status: MissionStatus.CompletedByHuman, PickedUpAt: null })).ToList();
        var back = $"{string.Join(", ", useless.GroupBy(Fate).Select(group => $"{Codes(group)} ({group.Key})"))}: lấy ra trả về kho để không giao hai lần";
        var why = $"{trip.Robot.RobotCode} có mạng lại sau khi chuyến {trip.TripCode} đã đóng, trong ngăn còn hàng của ";
        if (waiting.Count > 0)
            await incidents.RaiseAsync(new RaiseIncidentRequest
            {
                Type = "FAULT", RobotId = robotId, Alert = true, Cargo = IncidentCargoState.Onboard, MissionIds = waiting.Select(value => value.Id).ToList(), ClosedTripId = trip.Id,
                Slots = waiting.ToDictionary(value => value.Id, value => loaded[value.MissionCode]), Proposal = IncidentAction.Human, RobotError = true,
                Why = $"{why}{Codes(waiting)}: đơn rời hàng chờ, lấy hàng trong robot giao tay (không xuất kho lần 2)", Notes = useless.Count > 0 ? [$"Còn hàng của {back}"] : null
            }, cancellationToken);
        else if (useless.Count > 0) await WarnAsync(robotId, useless, why + back, cancellationToken);
    }

    private static string Fate(Mission mission) => mission.Status switch
    {
        MissionStatus.Assigned or MissionStatus.InProgress => $"{mission.Trip?.Robot.RobotCode} đang chạy lại",
        MissionStatus.Completed => $"{mission.Trip?.Robot.RobotCode} đã giao",
        MissionStatus.CompletedByHuman => "đã có người giao tay",
        MissionStatus.Cancelled => "đơn đã huỷ",
        _ => "không giao nữa"
    };

    /// <summary>Two robots for the same cargo: only people can sort that out. The Operator is told once per mission, as long as the alert is open.</summary>
    private async Task WarnAsync(Guid robotId, IReadOnlyList<Mission> missions, string why, CancellationToken ct)
    {
        var ids = missions.Select(value => value.Id).ToList();
        if (await db.Alerts.AnyAsync(alert => alert.RobotId == robotId && alert.Status != AlertStatus.Resolved && alert.AlertMissions.Count(link => ids.Contains(link.MissionId)) == ids.Count, ct)) return;
        await incidents.RaiseAsync(new RaiseIncidentRequest
        {
            Type = "FAULT", RobotId = robotId, Alert = true, Cargo = IncidentCargoState.None, MissionIds = ids, Proposal = IncidentAction.Notify, Why = why
        }, ct);
    }

    private static bool IsWaiting(Mission mission) => mission.Status is MissionStatus.Pending or MissionStatus.Rescheduled;
    private static string Codes(IEnumerable<Mission> missions) => string.Join(", ", missions.Select(value => value.MissionCode));
    private static string Robots(IEnumerable<Mission> missions) => string.Join(", ", missions.Select(value => value.Trip?.Robot.RobotCode).OfType<string>().Distinct());
}
