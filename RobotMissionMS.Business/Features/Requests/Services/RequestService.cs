using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Requests.Services;

public sealed class RequestService(RobotMissionDbContext db, IRequestCatalogRepository catalog, MissionWriter writer, TimeProvider clock,
    IMissionRealtimePublisher? realtime = null, IActivityRealtimePublisher? activityRealtime = null) : IRequestService
{
    public async Task<RequestRow> PreviewAsync(string floor, RequestRowInput input, CancellationToken cancellationToken = default) =>
        RequestRowRules.Check(input, await catalog.GetAsync(cancellationToken), floor, clock.GetUtcNow().UtcDateTime);

    public async Task<RequestCreateResult> CreateAsync(Guid userId, string floor, RequestRowInput input, CancellationToken cancellationToken = default)
    {
        var row = await PreviewAsync(floor, input, cancellationToken);
        if (!row.IsValid) return new RequestCreateResult(row, null);

        var now = clock.GetUtcNow().UtcDateTime;
        var zoneId = row.Department!.ZoneId;
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var batch = new Batch { Id = Guid.NewGuid(), BatchCode = (await catalog.NextCodesAsync(PublicCode.Import, 1, cancellationToken))[0], ZoneId = zoneId,
            Source = BatchSource.Manual, Status = BatchStatus.Committed, TotalRows = 1, AcceptedRows = 1, GeneratedMissions = row.Parts.Count,
            CreatedByUserId = userId, CommittedByUserId = userId, CreatedAt = now, UpdatedAt = now, CommittedAt = now };
        db.Batches.Add(batch);
        var missions = await writer.AddAsync([row], batch, userId, now, cancellationToken);
        var code = missions[0].RequestCode!;
        var target = $"Request:{missions[0].RequestId:D};Code:{code}";
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "MANUAL_REQUEST_CREATED", TargetObject = target, ZoneId = zoneId,
            EventKind = "info", DisplayText = $"Operator tạo {missions.Count} nhiệm vụ ({code}): {row.Item!.Name} × {row.Parts.Sum()} {row.Item.Unit} → {row.Department.Name}" });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (realtime is not null) await realtime.PublishQueueChangedAsync(floor, await db.CountWaitingAsync(zoneId, cancellationToken), cancellationToken);
        if (activityRealtime is not null)
            await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(now, "MANUAL_REQUEST_CREATED", target, userId), cancellationToken);
        return new RequestCreateResult(row, code);
    }
}
