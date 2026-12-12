using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Api.Imports;

public interface IImportService
{
    Task<byte[]> CreateTemplateAsync(CancellationToken cancellationToken = default);
    Task<ImportDraft> UploadAsync(Guid userId, string floor, IFormFile? file, CancellationToken cancellationToken = default);
    Task<ImportDraft> CreateDraftAsync(Guid userId, string floor, string fileName, ExcelImportFile content, CancellationToken cancellationToken = default);
    Task<ImportDraft> OpenHospitalFileAsync(Guid userId, string floor, string fileCode, CancellationToken cancellationToken = default);
    Task<ImportDraft> GetAsync(string code, string? floor, CancellationToken cancellationToken = default);
    Task<ImportDraft?> GetLatestAsync(Guid userId, string floor, CancellationToken cancellationToken = default);
    Task DiscardAsync(string code, Guid userId, string floor, CancellationToken cancellationToken = default);
    Task<ImportCommit> CommitAsync(string code, Guid userId, string floor, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImportHistoryItem>> ListAsync(string? floor, DateOnly? date, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<InboxFile>> ListHospitalFilesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Drafts keep what was typed; every read checks the rows again because a deadline may have passed in the meantime.</summary>
public sealed class ImportService(RobotMissionDbContext db, IExcelImportParser parser, IRequestCatalogRepository catalog, MissionWriter writer,
    TimeProvider clock, IMissionRealtimePublisher missionRealtime, IActivityRealtimePublisher activityRealtime,
    IOperationsRealtimePublisher realtime) : IImportService
{
    public const long MaximumUploadBytes = 10 * 1024 * 1024;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<byte[]> CreateTemplateAsync(CancellationToken cancellationToken = default) =>
        ImportTemplateBuilder.Build(await catalog.GetAsync(cancellationToken));

    public async Task<ImportDraft> UploadAsync(Guid userId, string floor, IFormFile? file, CancellationToken cancellationToken = default)
    {
        if (file is null) throw new ImportException(FrontendProblems.ImportNoFile);
        var name = ClientText.Limit(ClientText.Clean(Path.GetFileName(file.FileName)), 255);
        if (!name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)) throw new ImportException(FrontendProblems.ImportNotXlsx(name));
        if (file.Length > MaximumUploadBytes) throw new ImportException(FrontendProblems.ImportTooLarge);
        await using var content = file.OpenReadStream();
        return await CreateDraftAsync(userId, floor, name, parser.Parse(content), cancellationToken);
    }

    public Task<ImportDraft> CreateDraftAsync(Guid userId, string floor, string fileName, ExcelImportFile content, CancellationToken cancellationToken = default) =>
        SaveDraftAsync(userId, floor, fileName, content, null, cancellationToken);

    public async Task<ImportDraft> OpenHospitalFileAsync(Guid userId, string floor, string fileCode, CancellationToken cancellationToken = default)
    {
        var file = await db.HospitalFiles.AsNoTracking().SingleOrDefaultAsync(value => value.FileCode == fileCode && value.ReceivedAt <= Now, cancellationToken)
            ?? throw new ImportException(FrontendProblems.HospitalFileNotFound);
        if (file.ImportedBatchId is not null) throw new ImportException(FrontendProblems.HospitalFileImported);
        using var content = new MemoryStream(file.Content, writable: false);
        return await SaveDraftAsync(userId, floor, file.FileName, parser.Parse(content), file.Id, cancellationToken);
    }

    private async Task<ImportDraft> SaveDraftAsync(Guid userId, string floor, string fileName, ExcelImportFile content, Guid? hospitalFileId,
        CancellationToken cancellationToken)
    {
        var zoneId = await db.Zones.Where(zone => zone.Code == floor && zone.IsActive).Select(zone => (Guid?)zone.Id).SingleOrDefaultAsync(cancellationToken)
            ?? throw new ImportException(FrontendProblems.OperatorFloorNotConfigured);
        var now = Now;
        var rows = Check(content.Rows, await catalog.GetAsync(cancellationToken), floor, now);
        var batch = new Batch { Id = Guid.NewGuid(), BatchCode = (await catalog.NextCodesAsync(PublicCode.ImportDraft, 1, cancellationToken))[0], ZoneId = zoneId,
            FileName = fileName, TemplateVersion = ClientText.Limit(content.TemplateVersion, 30), HospitalFileId = hospitalFileId, Source = BatchSource.Import,
            Status = BatchStatus.Draft, CreatedByUserId = userId, CreatedAt = now, UpdatedAt = now };
        foreach (var row in rows)
        {
            var input = row.Input;
            var entity = new BatchRow { Id = Guid.NewGuid(), RowNo = input.RowNo, RequestCode = ClientText.Limit(input.RequestCode, 50),
                DepartmentCode = ClientText.Limit(input.Department, 50), ItemCode = ClientText.Limit(input.ItemCode, 50),
                QuantityText = ClientText.Limit(input.Quantity, 50), PriorityText = ClientText.Limit(input.Priority, 50),
                DeadlineText = ClientText.Limit(input.Deadline, 20), Note = ClientText.Limit(input.Note, 1000), CreatedAt = now };
            SetResult(entity, row, now);
            batch.BatchRows.Add(entity);
        }
        SetTotals(batch, rows);
        db.Batches.Add(batch);
        await db.SaveChangesAsync(cancellationToken);
        return ToDraft(batch, rows, await FileCodeAsync(hospitalFileId, cancellationToken));
    }

    public async Task<ImportDraft> GetAsync(string code, string? floor, CancellationToken cancellationToken = default)
    {
        var batch = await db.Batches.AsNoTracking().Include(value => value.Zone).Include(value => value.BatchRows)
            .SingleOrDefaultAsync(value => value.BatchCode == code && value.Status == BatchStatus.Draft, cancellationToken);
        if (batch?.Zone is null || floor is not null && batch.Zone.Code != floor) throw new ImportException(FrontendProblems.ImportNotFound);
        return ToDraft(batch, Check(Inputs(batch), await catalog.GetAsync(cancellationToken), batch.Zone.Code, Now), await FileCodeAsync(batch.HospitalFileId, cancellationToken));
    }

    /// <summary>The draft this operator left open (page reloaded, went to another screen). Drafts from earlier days are dropped.</summary>
    public async Task<ImportDraft?> GetLatestAsync(Guid userId, string floor, CancellationToken cancellationToken = default)
    {
        var mine = db.Batches.Where(value => value.Status == BatchStatus.Draft && value.CreatedByUserId == userId && value.Zone!.Code == floor);
        var today = VietnamTime.StartOfDay(Now);
        var stale = await mine.Where(value => value.CreatedAt < today).Include(value => value.BatchRows).ToListAsync(cancellationToken);
        if (stale.Count > 0) { db.Batches.RemoveRange(stale); await db.SaveChangesAsync(cancellationToken); }
        var code = await mine.OrderByDescending(value => value.CreatedAt).Select(value => value.BatchCode).FirstOrDefaultAsync(cancellationToken);
        return code is null ? null : await GetAsync(code, floor, cancellationToken);
    }

    private async Task<string?> FileCodeAsync(Guid? fileId, CancellationToken cancellationToken) => fileId is null ? null
        : await db.HospitalFiles.Where(file => file.Id == fileId).Select(file => file.FileCode).SingleOrDefaultAsync(cancellationToken);

    public async Task DiscardAsync(string code, Guid userId, string floor, CancellationToken cancellationToken = default)
    {
        var batch = await db.Batches.Include(value => value.Zone).Include(value => value.BatchRows)
            .SingleOrDefaultAsync(value => value.BatchCode == code && value.Status == BatchStatus.Draft, cancellationToken);
        if (batch is null) return;
        if (batch.Zone?.Code != floor || batch.CreatedByUserId != userId) throw new ImportException(FrontendProblems.ImportForbidden);
        db.Batches.Remove(batch);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ImportCommit> CommitAsync(string code, Guid userId, string floor, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var batch = await db.Batches.FromSqlInterpolated($"""SELECT * FROM public."Batches" WHERE "BatchCode" = {code} AND "Status" = 'DRAFT' FOR UPDATE""")
            .Include(value => value.Zone).Include(value => value.BatchRows).SingleOrDefaultAsync(cancellationToken);
        if (batch?.ZoneId is not { } zoneId || batch.Zone!.Code != floor) throw new ImportException(FrontendProblems.ImportNotFound);
        if (batch.CreatedByUserId != userId) throw new ImportException(FrontendProblems.ImportForbidden);

        var now = Now;
        var rows = Check(Inputs(batch), await catalog.GetAsync(cancellationToken), floor, now);
        var valid = rows.Where(row => row.IsValid).ToList();
        if (valid.Count == 0) throw new ImportException(FrontendProblems.ImportNoValidRows);
        if (batch.HospitalFileId is { } fileId) await MarkImportedAsync(fileId, batch.Id, userId, now, cancellationToken);

        batch.BatchCode = (await catalog.NextCodesAsync(PublicCode.Import, 1, cancellationToken))[0];
        batch.Status = BatchStatus.Committed;
        batch.CommittedAt = batch.UpdatedAt = now;
        batch.CommittedByUserId = userId;
        foreach (var (entity, row) in batch.BatchRows.Join(rows, entity => entity.RowNo, row => row.Input.RowNo, (entity, row) => (entity, row)))
            SetResult(entity, row, now);
        SetTotals(batch, rows);
        var missions = await writer.AddAsync(valid, batch, userId, now, cancellationToken);
        var target = $"Batch:{batch.Id:D}";
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "IMPORT_COMMITTED", TargetObject = target, ZoneId = zoneId,
            EventKind = "info", DisplayText = $"Operator import {batch.FileName}: {valid.Count} dòng hợp lệ → {missions.Count} nhiệm vụ" });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await missionRealtime.PublishQueueChangedAsync(floor, await db.CountWaitingAsync(zoneId, cancellationToken), cancellationToken);
        await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(now, "IMPORT_COMMITTED", target, userId), cancellationToken);
        // The inbox is shared by every floor.
        if (batch.HospitalFileId is not null) await realtime.PublishAsync("import.received", null, new { }, cancellationToken);
        return new ImportCommit(batch.BatchCode, batch.FileName ?? string.Empty, valid.Count, rows.Count - valid.Count, missions.Count);
    }

    public async Task<IReadOnlyList<ImportHistoryItem>> ListAsync(string? floor, DateOnly? date, CancellationToken cancellationToken = default)
    {
        var start = date is { } day ? VietnamTime.StartOfDay(day.ToDateTime(new TimeOnly(5, 0), DateTimeKind.Utc)) : VietnamTime.StartOfDay(Now);
        var end = start.AddDays(1);
        return await db.Batches.AsNoTracking()
            .Where(batch => batch.Status == BatchStatus.Committed && batch.CommittedAt >= start && batch.CommittedAt < end
                && (floor == null || batch.Zone!.Code == floor))
            .OrderByDescending(batch => batch.CommittedAt).ThenByDescending(batch => batch.BatchCode)
            .Select(batch => new ImportHistoryItem(batch.BatchCode, batch.Source == BatchSource.Manual ? null : batch.FileName,
                batch.CreatedByUser!.FullName, batch.CommittedAt!.Value, batch.TotalRows, batch.AcceptedRows, batch.RejectedRows, batch.GeneratedMissions))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Files of today, and older files nobody has imported yet.</summary>
    public async Task<IReadOnlyList<InboxFile>> ListHospitalFilesAsync(CancellationToken cancellationToken = default)
    {
        var now = Now;
        var today = VietnamTime.StartOfDay(now);
        return await db.HospitalFiles.AsNoTracking().Where(file => file.ReceivedAt <= now && (file.ReceivedAt >= today || file.ImportedBatchId == null))
            .OrderByDescending(file => file.ReceivedAt).ThenByDescending(file => file.FileCode)
            .Select(file => new InboxFile(file.FileCode, file.FileName, file.SenderName, file.ReceivedAt, file.RowCount, file.ImportedBatchId != null))
            .ToListAsync(cancellationToken);
    }

    private async Task MarkImportedAsync(Guid fileId, Guid batchId, Guid userId, DateTime now, CancellationToken cancellationToken)
    {
        var file = await db.HospitalFiles.FromSqlInterpolated($"""SELECT * FROM public."HospitalFiles" WHERE "Id" = {fileId} FOR UPDATE""")
            .SingleAsync(cancellationToken);
        if (file.ImportedBatchId is not null) throw new ImportException(FrontendProblems.HospitalFileImported);
        file.ImportedBatchId = batchId;
        file.ImportedAt = now;
        file.ImportedByUserId = userId;
    }

    private static List<RequestRow> Check(IEnumerable<RequestRowInput> inputs, RequestCatalogData catalog, string floor, DateTime now) =>
        inputs.Select(input => RequestRowRules.Check(input, catalog, floor, now)).ToList();

    // Drafts created before migration 024 have no text columns.
    private static IEnumerable<RequestRowInput> Inputs(Batch batch) => batch.BatchRows.OrderBy(row => row.RowNo).Select(row => new RequestRowInput(row.RowNo,
        row.RequestCode ?? string.Empty, row.DepartmentCode, row.ItemCode, row.QuantityText ?? row.Quantity?.ToString() ?? string.Empty,
        row.PriorityText ?? (row.Priority is { } priority ? DatabaseNames.Of(priority) : string.Empty), row.DeadlineText ?? string.Empty, row.Note ?? string.Empty));

    private static void SetResult(BatchRow entity, RequestRow row, DateTime now)
    {
        entity.IsValid = row.IsValid;
        entity.ErrorCode = row.Error is { } error ? DatabaseNames.Of(error) : null;
        entity.ErrorMessage = row.ErrorText() is { } text ? ClientText.Limit(text, 500) : null;
        entity.Quantity = row.IsValid ? row.Parts.Sum() : null;
        entity.Priority = row.IsValid ? row.Priority : null;
        entity.ZoneId = row.Department?.ZoneId;
        entity.DepartmentLocationId = row.Department?.Id;
        entity.ItemId = row.Item?.Id;
        entity.MissionTypeId = row.Item?.MissionTypeId;
        entity.SplitQuantities = System.Text.Json.JsonSerializer.Serialize(row.Parts);
        entity.MissionsToCreate = row.Parts.Count;
        entity.UpdatedAt = now;
    }

    private static void SetTotals(Batch batch, IReadOnlyCollection<RequestRow> rows)
    {
        batch.TotalRows = rows.Count;
        batch.AcceptedRows = rows.Count(row => row.IsValid);
        batch.RejectedRows = batch.TotalRows - batch.AcceptedRows;
        batch.GeneratedMissions = rows.Sum(row => row.Parts.Count);
    }

    private static ImportDraft ToDraft(Batch batch, IReadOnlyList<RequestRow> rows, string? fileCode) =>
        new(batch.BatchCode, batch.FileName ?? string.Empty, batch.TemplateVersion ?? string.Empty, batch.HospitalFileId is not null, rows, fileCode);
}
