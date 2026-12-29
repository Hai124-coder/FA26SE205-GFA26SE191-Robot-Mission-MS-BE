using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Requests.Services;

public sealed class RequestService(RobotMissionDbContext db, IRequestCatalogRepository catalog, MissionWriter writer, TimeProvider clock,
    IPlanCommandService plans, IMissionRealtimePublisher? realtime = null, IActivityRealtimePublisher? activityRealtime = null) : IRequestService
{
    /// <summary>The same goods for the same department again within this time is asked about first.</summary>
    private static readonly TimeSpan SimilarWithin = TimeSpan.FromMinutes(2);

    public async Task<RequestRow> PreviewAsync(string floor, RequestRowInput input, CancellationToken cancellationToken = default) =>
        RequestRowRules.Check(input, await catalog.GetAsync(cancellationToken), floor, clock.GetUtcNow().UtcDateTime);

    public async Task<RequestCreateResult> CreateAsync(Guid userId, string floor, RequestRowInput input, string? idempotencyKey = null, bool confirmed = false,
        CancellationToken cancellationToken = default)
    {
        // Looked for before the form is checked: its deadline may have passed since the first time.
        var batchId = string.IsNullOrWhiteSpace(idempotencyKey) ? (Guid?)null : BatchIdOf(userId, idempotencyKey.Trim(), input);
        if (batchId is { } sent && await CodeOfAsync(sent, cancellationToken) is { } known)
            return new RequestCreateResult(await PreviewAsync(floor, input, cancellationToken), known);

        var row = await PreviewAsync(floor, input, cancellationToken);
        if (!row.IsValid) return new RequestCreateResult(row, null);
        return await db.RetryOnConflictAsync(() => CreateOnceAsync(userId, floor, row, batchId, confirmed, cancellationToken), cancellationToken);
    }

    private async Task<RequestCreateResult> CreateOnceAsync(Guid userId, string floor, RequestRow row, Guid? batchId, bool confirmed, CancellationToken cancellationToken)
    {

        var now = clock.GetUtcNow().UtcDateTime;
        var zoneId = row.Department!.ZoneId;
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        if (batchId is { } id)
        {
            // One after another per floor: of two forms sent at the same moment the second sees what the first made.
            await db.Zones.FromSqlInterpolated($"SELECT * FROM public.\"Zones\" WHERE \"Id\" = {zoneId} FOR NO KEY UPDATE").AsNoTracking().SingleAsync(cancellationToken);
            if (await CodeOfAsync(id, cancellationToken) is { } known) return new RequestCreateResult(row, known);
            if (!confirmed && await SimilarAsync(row, now, cancellationToken) is { } similar) return new RequestCreateResult(row, null, similar);
        }
        var batch = new Batch { Id = batchId ?? Guid.NewGuid(), BatchCode = (await catalog.NextCodesAsync(PublicCode.Import, 1, cancellationToken))[0], ZoneId = zoneId,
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
        // After the commit: the plan may ask the AI over HTTP, which must not hold a lock.
        await plans.IncludeNewMissionsAsync(floor, "Tự soạn vì có đơn mới vào hàng chờ", cancellationToken);

        if (realtime is not null) await realtime.PublishQueueChangedAsync(floor, await db.CountWaitingAsync(zoneId, cancellationToken), cancellationToken);
        if (activityRealtime is not null)
            await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(now, "MANUAL_REQUEST_CREATED", target, userId), cancellationToken);
        return new RequestCreateResult(row, code);
    }

    /// <summary>The key only counts together with who sent it and what the form said, so a used key never hides a different order.</summary>
    private static Guid BatchIdOf(Guid userId, string key, RequestRowInput input) =>
        new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { userId, key, input })).AsSpan(0, 16));

    private Task<string?> CodeOfAsync(Guid batchId, CancellationToken cancellationToken) =>
        db.Requests.AsNoTracking().Where(request => request.BatchId == batchId).Select(request => (string?)request.RequestCode).SingleOrDefaultAsync(cancellationToken);

    private async Task<SimilarRequest?> SimilarAsync(RequestRow row, DateTime now, CancellationToken cancellationToken)
    {
        var (from, department, item, quantity) = (now - SimilarWithin, row.Department!.Id, row.Item!.Id, row.Parts.Sum());
        var recent = await db.Missions.AsNoTracking().Where(mission => mission.ToLocationId == department && mission.ItemId == item && mission.CreatedAt >= from
                && mission.RequestCode != null && mission.Status != MissionStatus.Cancelled)
            .GroupBy(mission => mission.RequestCode!)
            .Select(group => new { Code = group.Key, CreatedAt = group.Max(mission => mission.CreatedAt), Quantity = group.Sum(mission => mission.Quantity) })
            .Where(request => request.Quantity == quantity).OrderByDescending(request => request.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        return recent is null ? null : new SimilarRequest(recent.Code, recent.CreatedAt);
    }
}
