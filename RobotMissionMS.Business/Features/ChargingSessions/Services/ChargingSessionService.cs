using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.ChargingSessions.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.ChargingSessions.Services;

public sealed class ChargingSessionService(RobotMissionDbContext db) : IChargingSessionService
{
    public async Task<ChargingSessionListResult> ListAsync(ChargingSessionListQuery query, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, true) || (query.From is not null && query.To is not null && query.From > query.To))
            return ChargingSessionListResult.Failure(ChargingSessionReadError.InvalidQuery);

        var sessions = db.ChargingSessions.AsNoTracking().Include(x => x.Robot).Include(x => x.ChargingStation).ThenInclude(x => x.Location).ThenInclude(x => x.Zone).AsQueryable();
        if (operatorFloor is not null) sessions = sessions.Where(x => x.ChargingStation.Location.Zone.Code == operatorFloor);
        if (!string.IsNullOrWhiteSpace(query.RobotId)) sessions = sessions.Where(x => x.Robot.RobotCode == query.RobotId.Trim());
        if (!string.IsNullOrWhiteSpace(query.Station)) sessions = sessions.Where(x => x.ChargingStation.Name == query.Station.Trim() || x.ChargingStation.Location.Code == query.Station.Trim());
        if (query.From is { } from) sessions = sessions.Where(x => x.QueuedAt >= VietnamTime.RangeStart(from));
        if (query.To is { } to) sessions = sessions.Where(x => x.QueuedAt < VietnamTime.RangeEnd(to));

        var total = await sessions.CountAsync(cancellationToken);
        var rows = await sessions.OrderByDescending(x => x.QueuedAt).ThenByDescending(x => x.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(cancellationToken);
        return ChargingSessionListResult.Success(new PagedResponse<ChargingSessionResponse>
        {
            Items = rows.Select(x => ToResponse(x, DateTime.UtcNow)).ToList(), Page = query.Page, PageSize = query.PageSize, Total = total
        });
    }

    public async Task<ChargingSessionCommandResult> QueueAsync(Guid robotId, Guid stationId, Guid? actorUserId, DateTime now, CancellationToken cancellationToken = default, bool sendCharge = false)
    {
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var robot = await db.LockRobotAsync(robotId, cancellationToken);
        if (robot is null) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.RobotNotFound);
        var station = await db.ChargingStations.Include(x => x.Location).ThenInclude(x => x.Zone).SingleOrDefaultAsync(x => x.Id == stationId, cancellationToken);
        if (station is null) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.StationNotFound);
        if (station.Location.ZoneId != robot.ZoneId) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.FloorMismatch);
        if (await db.ChargingSessions.AnyAsync(x => x.RobotId == robotId && (x.Status == ChargingSessionStatus.Queued || x.Status == ChargingSessionStatus.Charging), cancellationToken))
            return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.ActiveSessionExists);
        if (station.Status != StationStatus.Operational) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.StationUnavailable);
        if (!robot.IsAvailableForWork()) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.RobotNotAvailable);

        var session = new ChargingSession { Id = Guid.NewGuid(), RobotId = robotId, ChargingStationId = stationId, QueuedAt = now, Status = ChargingSessionStatus.Queued };
        // Not ON_TRIP: no trip will ever end it. The session follows what the robot reports (FollowRobotAsync).
        robot.State = RobotState.Charging;
        db.ChargingSessions.Add(session);
        if (sendCharge && robot.IsConnected) db.RobotCommandOutbox.Add(RobotCommands.Create(robot, "CHARGE", now));
        db.ActivityLogs.Add(new ActivityLog { UserId = actorUserId, Timestamp = now, Action = "CHARGING_SESSION_QUEUED", TargetObject = $"ChargingSession:{session.Id:D}" });
        await db.SaveChangesAsync(cancellationToken);
        if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
        session.Robot = robot; session.ChargingStation = station;
        return ChargingSessionCommandResult.Success(ToResponse(session, now));
    }

    public async Task<ChargingSessionCommandResult> QueueToHomeStationAsync(Guid robotId, Guid? actorUserId, DateTime now, CancellationToken cancellationToken = default, bool sendCharge = false)
    {
        var stationId = await db.Robots.AsNoTracking().Where(x => x.Id == robotId)
            .Select(x => (Guid?)x.HomeChargingStationId).SingleOrDefaultAsync(cancellationToken);
        if (stationId is null)
        {
            var robotExists = await db.Robots.AsNoTracking().AnyAsync(x => x.Id == robotId, cancellationToken);
            return ChargingSessionCommandResult.Failure(robotExists ? ChargingSessionCommandError.RobotHasNoHomeStation : ChargingSessionCommandError.RobotNotFound);
        }
        return await QueueAsync(robotId, stationId.Value, actorUserId, now, cancellationToken, sendCharge);
    }

    public async Task<ChargingSessionCommandResult> StartAsync(Guid sessionId, DateTime now, CancellationToken cancellationToken = default)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var session = await LoadSessionForUpdateAsync(sessionId, cancellationToken);
        if (session is null) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.SessionNotFound);
        if (session.Status != ChargingSessionStatus.Queued) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.SessionNotQueued);
        if (session.Robot.DecommissionedAt is not null || session.Robot.AwaitingFirstConnection)
            return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.RobotNotAvailable);
        if (session.ChargingStation.Status != StationStatus.Operational) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.StationUnavailable);
        var active = await db.ChargingSessions.CountAsync(x => x.ChargingStationId == session.ChargingStationId && x.Status == ChargingSessionStatus.Charging, cancellationToken);
        if (active >= session.ChargingStation.Capacity) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.StationAtCapacity);

        session.Status = ChargingSessionStatus.Charging;
        session.StartedAt = now;
        session.BatteryAtStart = session.Robot.Battery;
        session.Robot.State = RobotState.Charging;
        db.ActivityLogs.Add(new ActivityLog { Timestamp = now, Action = "CHARGING_SESSION_STARTED", TargetObject = $"ChargingSession:{session.Id:D}" });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return ChargingSessionCommandResult.Success(ToResponse(session, now));
    }

    public Task<ChargingSessionCommandResult> CompleteAsync(Guid sessionId, int batteryAtEnd, DateTime now, CancellationToken cancellationToken = default) => FinishAsync(sessionId, batteryAtEnd, ChargingSessionStatus.Completed, now, cancellationToken);
    public Task<ChargingSessionCommandResult> InterruptAsync(Guid sessionId, int batteryAtEnd, DateTime now, CancellationToken cancellationToken = default) => FinishAsync(sessionId, batteryAtEnd, ChargingSessionStatus.Interrupted, now, cancellationToken);

    private async Task<ChargingSessionCommandResult> FinishAsync(Guid sessionId, int batteryAtEnd, ChargingSessionStatus finalStatus, DateTime now, CancellationToken cancellationToken)
    {
        if (batteryAtEnd is < 0 or > 100) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.InvalidBattery);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var session = await LoadSessionForUpdateAsync(sessionId, cancellationToken);
        if (session is null) return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.SessionNotFound);
        // A queued session may also complete: the robot reported it is idle at its station, with nothing left to charge.
        if (session.Status is not (ChargingSessionStatus.Charging or ChargingSessionStatus.Queued))
            return ChargingSessionCommandResult.Failure(ChargingSessionCommandError.SessionNotCharging);

        session.Status = finalStatus;
        session.EndedAt = now;
        session.BatteryAtEnd = batteryAtEnd;
        session.Robot.Battery = batteryAtEnd;
        await db.SetRobotStateAfterWorkAsync(session.Robot, cancellationToken, finishingChargingSessionId: session.Id);
        db.ActivityLogs.Add(new ActivityLog { Timestamp = now, Action = finalStatus == ChargingSessionStatus.Completed ? "CHARGING_SESSION_COMPLETED" : "CHARGING_SESSION_INTERRUPTED", TargetObject = $"ChargingSession:{session.Id:D}" });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return ChargingSessionCommandResult.Success(ToResponse(session, now));
    }

    public async Task<bool> StartBySelfAsync(Guid robotId, DateTime now, CancellationToken cancellationToken = default)
    {
        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var robot = await db.LockRobotAsync(robotId, cancellationToken);
        if (robot is not { State: RobotState.Available, HomeChargingStationId: { } stationId } || !robot.IsAvailableForWork()
            || await db.HasRobotWorkAsync(robot.Id, cancellationToken)) return false;
        var session = new ChargingSession
        {
            Id = Guid.NewGuid(), RobotId = robot.Id, ChargingStationId = stationId, QueuedAt = now, StartedAt = now, BatteryAtStart = robot.Battery, Status = ChargingSessionStatus.Charging
        };
        robot.State = RobotState.Charging;
        db.ChargingSessions.Add(session);
        db.ActivityLogs.Add(new ActivityLog
        {
            Timestamp = now, Action = "CHARGING_SESSION_STARTED", TargetObject = $"ChargingSession:{session.Id:D}", ZoneId = robot.ZoneId, EventKind = "info",
            DisplayText = $"{robot.RobotCode} về trạm, tự sạc pin ({robot.Battery}%)"
        });
        await db.SaveChangesAsync(cancellationToken);
        if (ownsTransaction) await transaction!.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> FollowRobotAsync(Guid robotId, string reportedStatus, int battery, DateTime now, CancellationToken cancellationToken = default)
    {
        var session = await db.ChargingSessions.AsNoTracking().Where(x => x.RobotId == robotId && (x.Status == ChargingSessionStatus.Queued || x.Status == ChargingSessionStatus.Charging))
            .OrderByDescending(x => x.QueuedAt).Select(x => new { x.Id, x.Status, x.QueuedAt }).FirstOrDefaultAsync(cancellationToken);
        if (session is null) return false;
        // Sent to charge: IDLE (after CANCEL), ERROR or RETURNING come before the station; the robot stays CHARGING in the database meanwhile.
        // IDLE after the robot confirmed CHARGE means it is back at its station with nothing left to charge.
        if (session.Status == ChargingSessionStatus.Queued && reportedStatus is "IDLE" or "ERROR" or "RETURNING")
        {
            var charge = await db.RobotCommandOutbox.AsNoTracking().Where(x => x.RobotId == robotId && x.CommandType == "CHARGE" && x.CreatedAt >= session.QueuedAt
                    && x.Status != RobotCommandOutboxStatus.Failed).OrderByDescending(x => x.CreatedAt).Select(x => new { x.DeliveredAt }).FirstOrDefaultAsync(cancellationToken);
            if (charge is not null && !(reportedStatus == "IDLE" && charge.DeliveredAt < now)) return false;
        }
        var level = Math.Clamp(battery, 0, 100);
        switch (reportedStatus)
        {
            case "CHARGING":
                if (session.Status == ChargingSessionStatus.Queued) await StartAsync(session.Id, now, cancellationToken);
                return false;
            case "IDLE":
                return (await CompleteAsync(session.Id, level, now, cancellationToken)).IsSuccess;
            default:
                return (await InterruptAsync(session.Id, level, now, cancellationToken)).IsSuccess;
        }
    }

    private async Task<ChargingSession?> LoadSessionForUpdateAsync(Guid sessionId, CancellationToken ct)
    {
        var robotId = await db.ChargingSessions.AsNoTracking().Where(session => session.Id == sessionId)
            .Select(session => (Guid?)session.RobotId).SingleOrDefaultAsync(ct);
        if (robotId is not { } id || await db.LockRobotAsync(id, ct) is null) return null;

        return await db.ChargingSessions.Include(session => session.Robot)
            .Include(session => session.ChargingStation).ThenInclude(station => station.Location).ThenInclude(location => location.Zone)
            .SingleOrDefaultAsync(session => session.Id == sessionId, ct);
    }

    private static string StatusCode(ChargingSessionStatus status) => status switch
    {
        ChargingSessionStatus.Queued => "QUEUED", ChargingSessionStatus.Charging => "CHARGING", ChargingSessionStatus.Completed => "COMPLETED",
        _ => "INTERRUPTED"
    };

    private static ChargingSessionResponse ToResponse(ChargingSession session, DateTime now)
    {
        var waitEnd = session.StartedAt ?? session.EndedAt ?? now;
        return new ChargingSessionResponse
        {
            Id = session.Id, RobotId = session.RobotId, RobotCode = session.Robot.RobotCode,
            ChargingStationId = session.ChargingStationId, Station = session.ChargingStation.Name, StationCode = session.ChargingStation.Location.Code,
            Floor = session.ChargingStation.Location.Zone.Code, QueuedAt = session.QueuedAt,
            StartedAt = session.StartedAt, EndedAt = session.EndedAt, BatteryAtStart = session.BatteryAtStart,
            BatteryAtEnd = session.BatteryAtEnd, Status = StatusCode(session.Status),
            WaitingDurationSeconds = Math.Max(0, (long)(waitEnd - session.QueuedAt).TotalSeconds)
        };
    }
}
