using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Robots.Services;

/// <summary>
/// Outbox rows for the command topic (contracts/mqtt.md): STOP, RESUME, CANCEL, CONFIRM, EXTEND, FAULT, RETURN, CHARGE, SKIP. The commandId
/// drops repeated deliveries; the robot answers each one with COMMAND_DONE.
/// </summary>
public static class RobotCommands
{
    /// <summary>An older command is not repeated: the robot may stand somewhere else by now (contracts/mqtt.md 2e).</summary>
    public const int RepeatMinutes = 10;

    /// <summary>A person decided this STOP or RESUME. The robot lets only such a RESUME end a STOP pressed by a person (contracts/mqtt.md v1.3).</summary>
    public static readonly IReadOnlyDictionary<string, object> ByOperator = new Dictionary<string, object> { ["by"] = "OPERATOR" };

    /// <summary>
    /// The robot gets this command without a new one: it waits to be sent or the outbox still repeats it. With confirmedSince a command created
    /// after that time counts too when the robot confirmed it.
    /// </summary>
    public static Task<bool> IsOnItsWayAsync(this RobotMissionDbContext db, Guid robotId, string command, DateTime now, CancellationToken ct, DateTime? confirmedSince = null)
    {
        var since = now.AddMinutes(-RepeatMinutes);
        return db.RobotCommandOutbox.AnyAsync(row => row.RobotId == robotId && row.CommandType == command
            && (row.Status == RobotCommandOutboxStatus.Pending || row.Status == RobotCommandOutboxStatus.Processing
                || row.Status == RobotCommandOutboxStatus.Sent && row.SentAt >= since
                || row.Status == RobotCommandOutboxStatus.Delivered && confirmedSince != null && row.CreatedAt >= confirmedSince), ct);
    }

    public static RobotCommandOutbox Create(Robot robot, string command, DateTime now, IReadOnlyDictionary<string, object>? fields = null)
    {
        var id = Guid.NewGuid();
        var payload = new Dictionary<string, object> { ["commandId"] = id, ["command"] = command, ["issuedAt"] = now, ["robotId"] = robot.RobotCode };
        foreach (var (key, value) in fields ?? new Dictionary<string, object>()) payload[key] = value;
        return new RobotCommandOutbox
        {
            Id = id, CommandType = command, RobotId = robot.Id, Topic = $"rmms/v1/{robot.RobotCode}/command", PayloadJson = JsonSerializer.Serialize(payload),
            Status = RobotCommandOutboxStatus.Pending, AttemptCount = 0, NextAttemptAt = now, CreatedAt = now, UpdatedAt = now
        };
    }
}
