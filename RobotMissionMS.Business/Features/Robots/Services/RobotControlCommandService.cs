using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Robots.Services;

/// <summary>
/// Queues immediate safety commands in the same durable MQTT outbox used for trip dispatch.
/// A command is accepted only while the robot has a current MQTT heartbeat, so the API does
/// not claim delivery to an offline robot. STOP is never refused for another reason. A robot
/// stopped by an incident (ERROR) goes on from the incident, not with RESUME.
/// </summary>
public sealed class RobotControlCommandService(
    RobotMissionDbContext db,
    TimeProvider? timeProvider = null,
    IActivityRealtimePublisher? activityRealtime = null) : IRobotControlCommandService
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<RobotControlCommandResult> EnqueueAsync(
        Guid actorUserId,
        Guid robotId,
        string? operatorFloor,
        RobotControlCommandRequest request,
        CancellationToken cancellationToken = default)
    {
        if (actorUserId == Guid.Empty || robotId == Guid.Empty || request is null)
            return RobotControlCommandResult.Failure(RobotControlCommandError.InvalidRequest);

        var command = request.Command?.Trim().ToUpperInvariant();
        if (command is not ("STOP" or "RESUME"))
            return RobotControlCommandResult.Failure(RobotControlCommandError.InvalidRequest);

        var robot = await db.Robots
            .Include(value => value.Zone)
            .SingleOrDefaultAsync(value => value.Id == robotId, cancellationToken);
        if (robot is null)
            return RobotControlCommandResult.Failure(RobotControlCommandError.RobotNotFound);

        if (!string.IsNullOrWhiteSpace(operatorFloor)
            && !string.Equals(robot.Zone.Code, operatorFloor.Trim(), StringComparison.OrdinalIgnoreCase))
            return RobotControlCommandResult.Failure(RobotControlCommandError.FloorForbidden);

        if (!robot.IsConnected)
            return RobotControlCommandResult.Failure(RobotControlCommandError.RobotNotConnected);

        if (command == "RESUME" && robot.State == RobotState.Error)
            return RobotControlCommandResult.Failure(RobotControlCommandError.OpenIncident);

        var now = clock.GetUtcNow().UtcDateTime;
        var outbox = RobotCommands.Create(robot, command, now, RobotCommands.ByOperator);
        var commandId = outbox.Id;
        db.RobotCommandOutbox.Add(outbox);
        db.ActivityLogs.Add(new ActivityLog
        {
            UserId = actorUserId,
            Timestamp = now,
            Action = $"ROBOT_{command}_QUEUED",
            TargetObject = $"RobotCommandOutbox:{commandId:D}",
            ZoneId = robot.ZoneId,
            EventKind = command == "STOP" ? "warn" : "info",
            DisplayText = command == "STOP" ? $"Đã gửi lệnh dừng khẩn tới {robot.RobotCode}" : $"Đã cho {robot.RobotCode} chạy tiếp sau dừng khẩn",
        });
        await db.SaveChangesAsync(cancellationToken);

        if (activityRealtime is not null)
        {
            await activityRealtime.PublishAsync(
                robot.Zone.Code,
                new ActivityRealtimeEvent(now, $"ROBOT_{command}_QUEUED", $"RobotCommandOutbox:{commandId:D}", actorUserId),
                cancellationToken);
        }

        return RobotControlCommandResult.Success(new RobotControlCommandResponse
        {
            CommandId = commandId,
            RobotId = robot.Id,
            Command = command,
            Status = "PENDING",
            IssuedAt = now,
        });
    }
}
