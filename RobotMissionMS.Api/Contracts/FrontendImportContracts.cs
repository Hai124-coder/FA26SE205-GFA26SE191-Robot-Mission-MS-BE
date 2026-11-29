using RobotMissionMS.Api.Imports;

namespace RobotMissionMS.Api.Contracts;

public sealed record FrontendImportDraft(string Id, string Status, string FileName, string Warning,
    IReadOnlyList<FrontendImportRow> Rows, FrontendImportSummary Summary);
public sealed record FrontendImportRow(int Row, string? RequestCode, string Department, string DepartmentName,
    string ItemCode, string? ItemName, string? Unit, int? Quantity, string? Priority, string? Deadline,
    string? Note, string? MissionType, string? TypeName, string? Floor, string? PickupName, int? CapPerSlot,
    bool Valid, string? Error, IReadOnlyList<FrontendSplit>? Parts);
public sealed record FrontendImportSummary(int Total, int Valid, int Invalid, int Tasks, int Requests);
public sealed record FrontendImportHistory(IReadOnlyList<FrontendImportHistoryItem> Items);
public sealed record FrontendImportHistoryItem(string Id, string FileName, string By, string Time, int Total,
    int Accepted, int Rejected, int Tasks, string Status);
public sealed record FrontendImportCommit(string Id, string Status, string FileName, int Accepted, int Rejected, int Tasks);
public sealed record FrontendHospitalFiles(IReadOnlyList<FrontendHospitalFile> Items);
public sealed record FrontendHospitalFile(string Id, string FileName, string From, string ReceivedAt, int Rows, bool Imported);

public static class FrontendImportContractMapper
{
    public static FrontendImportDraft ToFrontendDraft(this ImportBatchResponse batch)
    {
        var rows = batch.Rows.Select(row => new FrontendImportRow(row.RowNo, row.RequestCode, row.Department,
            row.Department, row.ItemCode, null, null, row.Quantity, row.Priority, row.Deadline, row.Note, null,
            null, null, null, null, row.Valid, row.Error, row.Split.Select(quantity => new FrontendSplit(quantity, 0)).ToList())).ToList();
        return new FrontendImportDraft(batch.ImportId.ToString("D"), batch.Status, batch.FileName ?? "Import.xlsx",
            string.Join(" ", batch.Warnings), rows, new FrontendImportSummary(batch.TotalRows, batch.ValidRows,
                batch.InvalidRows, batch.TasksToCreate, rows.Where(row => row.Valid).Select(row => row.RequestCode ?? $"row-{row.Row}").Distinct().Count()));
    }

    public static FrontendImportHistory ToFrontendHistory(this IReadOnlyList<ImportListItemResponse> batches) => new(
        batches.Select(batch => new FrontendImportHistoryItem(batch.ImportId.ToString("D"), batch.FileName ?? "Import.xlsx",
            string.Empty, batch.CreatedAt.ToLocalTime().ToString("HH:mm"), batch.TotalRows, batch.ValidRows,
            batch.InvalidRows, batch.TasksToCreate, batch.Status)).ToList());

    public static FrontendImportCommit ToFrontendCommit(this ImportCommitResponse response, string fileName = "Import.xlsx") =>
        new(response.ImportId.ToString("D"), response.Status, fileName, response.AcceptedRows, response.RejectedRows, response.GeneratedMissions);

    public static FrontendHospitalFiles ToFrontendHospitalFiles(this IReadOnlyList<HospitalFileResponse> files) => new(files.Select(file =>
        new FrontendHospitalFile(file.Id.ToString("D"), file.FileName, file.SenderName ?? "Bệnh viện",
            file.ReceivedAt.ToLocalTime().ToString("HH:mm"), 0, file.IsImported)).ToList());
}
