using System.Text.Json;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Robots.Services;

/// <summary>
/// Outbox rows for the command topic (contracts/mqtt.md): STOP, RESUME, CANCEL, CONFIRM, EXTEND, FAULT, RETURN, CHARGE, SKIP. The commandId
/// drops repeated deliveries; the robot answers each one with COMMAND_DONE.
/// </summary>
public static class RobotCommands
{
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
