using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Mqtt;

/// <summary>
/// Sends the commands of the outbox. While the broker is gone nothing is taken: BROKER_DOWN tells the Operator, and the commands go out in
/// their order once it is back.
/// </summary>
public sealed class RobotCommandOutboxProcessor(IServiceScopeFactory scopes, IRobotCommandPublisher publisher, RobotLiveStore store, IOptions<MqttOptions> options,
    ILogger<RobotCommandOutboxProcessor> logger)
{
    private readonly MqttOptions settings = options.Value;
    private readonly string workerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    public async Task<bool> ProcessOneAsync(CancellationToken cancellationToken = default)
    {
        if (store.IsBrokerLost) return false;
        RobotCommandOutbox? command;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
            await using var transaction = db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;
            var now = DateTime.UtcNow;
            command = await db.RobotCommandOutbox.FromSqlInterpolated($"""
                SELECT * FROM public."RobotCommandOutbox"
                WHERE ("Status" = 'PENDING'::public.robot_command_outbox_status AND "NextAttemptAt" <= {now})
                   OR ("Status" = 'PROCESSING'::public.robot_command_outbox_status AND "LockedUntil" <= {now})
                ORDER BY "NextAttemptAt", "CreatedAt"
                FOR UPDATE SKIP LOCKED
                LIMIT 1
                """).SingleOrDefaultAsync(cancellationToken);
            if (command is null)
            {
                if (transaction is not null) await transaction.CommitAsync(cancellationToken);
                return false;
            }
            command.Status = RobotCommandOutboxStatus.Processing;
            command.LockedBy = workerId;
            command.LockedUntil = now.AddSeconds(Math.Clamp(settings.LockSeconds, 5, 300));
            command.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }

        try
        {
            await publisher.PublishAsync(command.Topic, command.PayloadJson, cancellationToken);
            await MarkSentAsync(command.Id, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "MQTT publish failed for outbox command {CommandId}.", command.Id);
            await MarkFailureAsync(command.Id, exception.Message, cancellationToken);
        }
        return true;
    }

    /// <summary>
    /// SENT only means the broker took it. A command a connected robot did not answer with COMMAND_DONE goes out again with the same
    /// commandId (the robot drops the repeat and answers again). After MaxResends it fails: a robot that does not take an order, STOP,
    /// CANCEL, CHARGE or SKIP is handled as a robot fault (docs/03 B1/B2); any other command is only logged (contracts/mqtt.md 2e).
    /// Rows of a robot that is offline wait: DISCONNECTED covers that robot. An order is repeated only while its trip still waits for the robot.
    /// </summary>
    public async Task ResendUnconfirmedAsync(CancellationToken cancellationToken = default)
    {
        if (store.IsBrokerLost) return;
        List<RobotCommandOutbox> failed;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
            await using var transaction = db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;
            var now = DateTime.UtcNow;
            var due = now.AddSeconds(-Math.Clamp(settings.AckTimeoutSeconds, 5, 300));
            var since = now.AddMinutes(-RobotCommands.RepeatMinutes);
            var rows = await db.RobotCommandOutbox.FromSqlInterpolated($"""
                SELECT o.* FROM public."RobotCommandOutbox" o JOIN public."Robots" r ON r."Id" = o."RobotId" LEFT JOIN public."Trips" t ON t."Id" = o."TripId"
                WHERE o."Status" = 'SENT'::public.robot_command_outbox_status AND o."DeliveredAt" IS NULL AND o."SentAt" <= {due} AND r."IsConnected"
                    AND CASE WHEN o."CommandType" = 'DISPATCH_TRIP' THEN t."Status" = 'DISPATCHED'::public.trip_status AND r."State" = 'ON_TRIP'::public.robot_state
                        ELSE o."SentAt" >= {since} END
                ORDER BY o."SentAt"
                FOR UPDATE OF o SKIP LOCKED
                LIMIT 50
                """).ToListAsync(cancellationToken);
            var max = Math.Clamp(settings.MaxResends, 0, 10);
            foreach (var row in rows)
            {
                row.UpdatedAt = now;
                if (row.ResendCount < max)
                {
                    row.ResendCount++;
                    row.Status = RobotCommandOutboxStatus.Pending;
                    row.NextAttemptAt = now;
                    row.LastError = "No COMMAND_DONE from the robot.";
                }
                else row.Status = RobotCommandOutboxStatus.Failed;
            }
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            failed = rows.Where(row => row.Status == RobotCommandOutboxStatus.Failed).ToList();
        }
        foreach (var row in failed)
        {
            logger.LogWarning("Robot {RobotId} did not confirm {Command} {CommandId} after {Count} sends.", row.RobotId, row.CommandType, row.Id, row.ResendCount + 1);
            await ReportFailedAsync(row, "MQTT_COMMAND_UNCONFIRMED", (robot, name) => $"{robot} không xác nhận lệnh {name} sau {row.ResendCount + 1} lần gửi", cancellationToken);
        }
    }

    private static readonly HashSet<string> RobotChangingCommands = new(StringComparer.Ordinal) { "DISPATCH_TRIP", "STOP", "CANCEL", "CHARGE", "SKIP" };

    /// <summary>A command given up: the Operator gets a robot fault when the robot does not do what the database says, otherwise a line in the log.</summary>
    private async Task ReportFailedAsync(RobotCommandOutbox row, string action, Func<string, string, string> sentence, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var robot = await db.Robots.AsNoTracking().Where(value => value.Id == row.RobotId).Select(value => new { value.RobotCode, value.ZoneId }).SingleAsync(cancellationToken);
        var text = sentence(robot.RobotCode, row.CommandType == "DISPATCH_TRIP" ? "giao chuyến" : row.CommandType);
        if (RobotChangingCommands.Contains(row.CommandType))
        {
            await scope.ServiceProvider.GetRequiredService<IIncidentCommandService>().RaiseAsync(new RaiseIncidentRequest
            {
                Type = "FAULT", RobotId = row.RobotId, RobotError = true, SkipIfOpen = true, Notes = [text]
            }, cancellationToken);
            return;
        }
        db.ActivityLogs.Add(new ActivityLog
        {
            Timestamp = DateTime.UtcNow, Action = action, TargetObject = $"RobotCommandOutbox:{row.Id:D}", ZoneId = robot.ZoneId, EventKind = "warn", DisplayText = text
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task MarkSentAsync(Guid id, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var now = DateTime.UtcNow;
        // One statement: a COMMAND_DONE that came back before this (DELIVERED) is not overwritten.
        await db.RobotCommandOutbox.Where(item => item.Id == id && item.Status == RobotCommandOutboxStatus.Processing && item.LockedBy == workerId)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, RobotCommandOutboxStatus.Sent).SetProperty(item => item.SentAt, now)
                .SetProperty(item => item.LockedBy, (string?)null).SetProperty(item => item.LockedUntil, (DateTime?)null).SetProperty(item => item.UpdatedAt, now), cancellationToken);
    }

    private async Task MarkFailureAsync(Guid id, string error, CancellationToken cancellationToken)
    {
        if (await CountFailureAsync(id, error, cancellationToken) is not { } failed) return;
        await ReportFailedAsync(failed, "MQTT_COMMAND_FAILED", (robot, name) => $"Không gửi được lệnh {name} tới {robot} sau {failed.AttemptCount} lần", cancellationToken);
    }

    /// <summary>The command when it is given up, null when it is tried again.</summary>
    private async Task<RobotCommandOutbox?> CountFailureAsync(Guid id, string error, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var command = await db.RobotCommandOutbox.SingleOrDefaultAsync(item => item.Id == id && item.Status == RobotCommandOutboxStatus.Processing && item.LockedBy == workerId, cancellationToken);
        if (command is null) return null;
        var now = DateTime.UtcNow;
        command.AttemptCount++;
        command.LastError = error.Length <= 2000 ? error : error[..2000];
        command.LockedBy = null;
        command.LockedUntil = null;
        command.UpdatedAt = now;
        if (command.AttemptCount >= Math.Clamp(settings.MaxAttempts, 1, 100)) command.Status = RobotCommandOutboxStatus.Failed;
        else
        {
            command.Status = RobotCommandOutboxStatus.Pending;
            command.NextAttemptAt = now.AddSeconds(Math.Min(300, Math.Pow(2, command.AttemptCount)));
        }
        await db.SaveChangesAsync(cancellationToken);
        return command.Status == RobotCommandOutboxStatus.Failed ? command : null;
    }
}
