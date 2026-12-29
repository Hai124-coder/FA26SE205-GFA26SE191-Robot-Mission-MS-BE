using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Plans.Services;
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
    /// <param name="includeImported">Rows an earlier file has created already: true creates them again, false leaves them out, null refuses the commit so that the operator is asked.</param>
    Task<ImportCommit> CommitAsync(string code, Guid userId, string floor, bool? includeImported = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImportHistoryItem>> ListAsync(string? floor, DateOnly? date, CancellationToken cancellationToken = default);
    /// <param name="floor">Only files with rows for this floor, and files no floor can be told from.</param>
    Task<IReadOnlyList<InboxFile>> ListHospitalFilesAsync(string? floor, CancellationToken cancellationToken = default);
}

/// <summary>Drafts keep what was typed; every read checks the rows again because a deadline may have passed in the meantime.</summary>
public sealed class ImportService(RobotMissionDbContext db, IExcelImportParser parser, IRequestCatalogRepository catalog, MissionWriter writer,
    TimeProvider clock, IPlanCommandService plans, IMissionRealtimePublisher missionRealtime, IActivityRealtimePublisher activityRealtime,
    IOperationsRealtimePublisher realtime, HospitalFileFloors fileFloors) : IImportService
{
    public const long MaximumUploadBytes = 10 * 1024 * 1024;

    /// <summary>Without a request code the same row counts as imported already only within this time: tomorrow the department may need the same goods again.</summary>
    private static readonly TimeSpan SameRowWithin = TimeSpan.FromHours(12);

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
        SetTotals(batch, rows.Count, rows.Where(row => row.IsValid).ToList());
        db.Batches.Add(batch);
        await db.SaveChangesAsync(cancellationToken);
        return await ToDraftAsync(batch, rows, now, cancellationToken);
    }

    public async Task<ImportDraft> GetAsync(string code, string? floor, CancellationToken cancellationToken = default)
    {
        var batch = await db.Batches.AsNoTracking().Include(value => value.Zone).Include(value => value.BatchRows)
            .SingleOrDefaultAsync(value => value.BatchCode == code && value.Status == BatchStatus.Draft, cancellationToken);
        if (batch?.Zone is null || floor is not null && batch.Zone.Code != floor) throw new ImportException(FrontendProblems.ImportNotFound);
        var now = Now;
        return await ToDraftAsync(batch, Check(Inputs(batch), await catalog.GetAsync(cancellationToken), batch.Zone.Code, now), now, cancellationToken);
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

    public async Task<ImportCommit> CommitAsync(string code, Guid userId, string floor, bool? includeImported = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(cancellationToken);
        var batch = await db.Batches.FromSqlInterpolated($"""SELECT * FROM public."Batches" WHERE "BatchCode" = {code} AND "Status" = 'DRAFT' FOR UPDATE""")
            .Include(value => value.Zone).Include(value => value.BatchRows).SingleOrDefaultAsync(cancellationToken);
        if (batch?.ZoneId is not { } zoneId || batch.Zone!.Code != floor) throw new ImportException(FrontendProblems.ImportNotFound);
        if (batch.CreatedByUserId != userId) throw new ImportException(FrontendProblems.ImportForbidden);
        // One after another per floor: of the same file sent twice at the same moment the second sees the rows of the first.
        await db.Zones.FromSqlInterpolated($"SELECT * FROM public.\"Zones\" WHERE \"Id\" = {zoneId} FOR NO KEY UPDATE").AsNoTracking().SingleAsync(cancellationToken);

        var now = Now;
        var rows = Check(Inputs(batch), await catalog.GetAsync(cancellationToken), floor, now);
        if (!rows.Any(row => row.IsValid)) throw new ImportException(FrontendProblems.ImportNoValidRows);
        if (batch.HospitalFileId is { } fileId) await MarkImportedAsync(fileId, batch.Id, userId, now, cancellationToken);
        var imported = await ImportedBeforeAsync(rows, now, cancellationToken);
        var created = rows.Where(row => row.IsValid && (includeImported == true || !imported.ContainsKey(row.Input.RowNo))).ToList();
        if (imported.Count > 0 && includeImported is null || created.Count == 0) throw new ImportException(FrontendProblems.ImportRowsImported(imported.Count));

        batch.BatchCode = (await catalog.NextCodesAsync(PublicCode.Import, 1, cancellationToken))[0];
        batch.Status = BatchStatus.Committed;
        batch.CommittedAt = batch.UpdatedAt = now;
        batch.CommittedByUserId = userId;
        foreach (var (entity, row) in batch.BatchRows.Join(rows, entity => entity.RowNo, row => row.Input.RowNo, (entity, row) => (entity, row)))
        {
            SetResult(entity, row, now);
            if (row.IsValid && includeImported != true && imported.TryGetValue(row.Input.RowNo, out var before)) SetSkipped(entity, before, now);
        }
        SetTotals(batch, rows.Count, created);
        var skipped = rows.Count(row => row.IsValid) - created.Count;
        var missions = await writer.AddAsync(created, batch, userId, now, cancellationToken);
        var target = $"Batch:{batch.Id:D}";
        db.ActivityLogs.Add(new ActivityLog { UserId = userId, Timestamp = now, Action = "IMPORT_COMMITTED", TargetObject = target, ZoneId = zoneId,
            EventKind = "info", DisplayText = $"Operator import {batch.FileName}: {created.Count} dòng hợp lệ → {missions.Count} nhiệm vụ"
                + (skipped > 0 ? $", bỏ {skipped} dòng đã nhập trước đó" : string.Empty) });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await plans.IncludeNewMissionsAsync(floor, "Tự soạn vì có đơn mới từ file Excel", cancellationToken);

        await missionRealtime.PublishQueueChangedAsync(floor, await db.CountWaitingAsync(zoneId, cancellationToken), cancellationToken);
        await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(now, "IMPORT_COMMITTED", target, userId), cancellationToken);
        // A file can have rows for more than one floor.
        if (batch.HospitalFileId is not null) await realtime.PublishAsync("import.received", null, new { }, cancellationToken);
        return new ImportCommit(batch.BatchCode, batch.FileName ?? string.Empty, created.Count, skipped, rows.Count - created.Count - skipped, missions.Count);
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
    public async Task<IReadOnlyList<InboxFile>> ListHospitalFilesAsync(string? floor, CancellationToken cancellationToken = default)
    {
        var now = Now;
        var today = VietnamTime.StartOfDay(now);
        var files = await db.HospitalFiles.AsNoTracking().Where(file => file.ReceivedAt <= now && (file.ReceivedAt >= today || file.ImportedBatchId == null))
            .OrderByDescending(file => file.ReceivedAt).ThenByDescending(file => file.FileCode)
            .Select(file => new { file.Id, Row = new InboxFile(file.FileCode, file.FileName, file.SenderName, file.ReceivedAt, file.RowCount, file.ImportedBatchId != null) })
            .ToListAsync(cancellationToken);
        var floors = await fileFloors.OfAsync(db, files.Select(file => file.Id).ToList(), cancellationToken);
        return files.Where(file => floor is null || !floors.Contains(file.Id) || floors[file.Id].Contains(floor)).Select(file => file.Row).ToList();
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

    /// <summary>
    /// The valid rows an earlier file has created already, by row number. A request code of the hospital stands for one request, but a later file may add goods
    /// to it, so the department, the goods and the quantity have to be the same too. Rows whose missions were all cancelled may come again.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, ImportedRow>> ImportedBeforeAsync(IReadOnlyCollection<RequestRow> rows, DateTime now, CancellationToken cancellationToken)
    {
        var valid = rows.Where(row => row.IsValid).ToList();
        var codes = valid.Select(row => row.Input.RequestCode).Where(code => code.Length > 0).Distinct().ToArray();
        var items = valid.Select(row => (Guid?)row.Item!.Id).Distinct().ToArray();
        var from = now - SameRowWithin;
        var earlier = await db.BatchRows.AsNoTracking()
            .Where(row => row.IsValid && row.Batch.Status == BatchStatus.Committed && items.Contains(row.ItemId)
                && (codes.Contains(row.RequestCode) || string.IsNullOrEmpty(row.RequestCode) && row.Batch.CommittedAt >= from)
                && db.Missions.Any(mission => mission.BatchId == row.BatchId && mission.ItemId == row.ItemId && mission.ToLocationId == row.DepartmentLocationId
                    && mission.Status != MissionStatus.Cancelled))
            .Select(row => new { Row = row, At = row.Batch.CommittedAt!.Value, row.Batch.FileName }).ToListAsync(cancellationToken);
        var last = earlier.GroupBy(old => RowKey.Of(old.Row.RequestCode, old.Row.DepartmentLocationId, old.Row.ItemId, old.Row.Quantity, old.Row.Priority,
            old.Row.DeadlineText, old.Row.Note)).ToDictionary(group => group.Key, group => group.MaxBy(old => old.At)!);
        return valid.Select(row => (row.Input.RowNo, Before: last.GetValueOrDefault(RowKey.Of(row.Input.RequestCode, row.Department!.Id, row.Item!.Id, row.Parts.Sum(),
                row.Priority, row.Input.Deadline, row.Input.Note))))
            .Where(row => row.Before is not null).ToDictionary(row => row.RowNo, row => new ImportedRow(row.Before!.At, row.Before.FileName ?? string.Empty));
    }

    /// <summary>What makes two rows the same. With a request code the priority, the deadline and the note do not matter: a file sent again may correct them.</summary>
    private sealed record RowKey(string RequestCode, Guid? Department, Guid? Item, int? Quantity, MissionPriority? Priority, string Deadline, string Note)
    {
        public static RowKey Of(string? code, Guid? department, Guid? item, int? quantity, MissionPriority? priority, string? deadline, string? note) =>
            string.IsNullOrEmpty(code) ? new RowKey(string.Empty, department, item, quantity, priority, deadline ?? string.Empty, note ?? string.Empty)
                : new RowKey(code, department, item, quantity, null, string.Empty, string.Empty);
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

    /// <summary>A good row that is not created again must not count as imported from this file later.</summary>
    private static void SetSkipped(BatchRow entity, ImportedRow before, DateTime now)
    {
        entity.IsValid = false;
        entity.ErrorCode = "ALREADY_IMPORTED";
        entity.ErrorMessage = $"Đã nhập lúc {VietnamTime.When(before.At, now)} từ {before.FileName}, không tạo lại";
        entity.SplitQuantities = "[]";
        entity.MissionsToCreate = 0;
    }

    private static void SetTotals(Batch batch, int total, IReadOnlyCollection<RequestRow> accepted)
    {
        batch.TotalRows = total;
        batch.AcceptedRows = accepted.Count;
        batch.RejectedRows = total - accepted.Count;
        batch.GeneratedMissions = accepted.Sum(row => row.Parts.Count);
    }

    private async Task<ImportDraft> ToDraftAsync(Batch batch, IReadOnlyList<RequestRow> rows, DateTime now, CancellationToken cancellationToken) =>
        new(batch.BatchCode, batch.FileName ?? string.Empty, batch.TemplateVersion ?? string.Empty, batch.HospitalFileId is not null, rows,
            await ImportedBeforeAsync(rows, now, cancellationToken), await FileCodeAsync(batch.HospitalFileId, cancellationToken));
}
