using RobotMissionMS.Api.Imports;
using RobotMissionMS.Business.Common;

namespace RobotMissionMS.Api.Contracts;

public sealed record FrontendImportDraft(string Id, string Status, string FileName, string Warning,
    IReadOnlyList<FrontendRequestRow> Rows, FrontendImportSummary Summary, string? FileId = null);
public sealed record FrontendImportSummary(int Total, int Valid, int Invalid, int Tasks, int Requests);
public sealed record FrontendImportHistory(IReadOnlyList<FrontendImportHistoryItem> Items);
public sealed record FrontendImportHistoryItem(string Id, string FileName, string By, string Time, int Total,
    int Accepted, int Rejected, int Tasks, string Status);
public sealed record FrontendImportCommit(string Id, string Status, string FileName, int Accepted, int Rejected, int Tasks);
public sealed record FrontendHospitalFiles(IReadOnlyList<FrontendHospitalFile> Items);
public sealed record FrontendHospitalFile(string Id, string FileName, string From, string ReceivedAt, int Rows, bool Imported);

public static class FrontendImportContractMapper
{
    public static FrontendImportDraft ToFrontend(this ImportDraft draft)
    {
        var rows = draft.Rows.Select(row => row.ToFrontend()).ToList();
        var valid = rows.Where(row => row.Valid).ToList();
        return new FrontendImportDraft(draft.Code, "DRAFT", draft.FileName, Warning(draft), rows, new FrontendImportSummary(rows.Count, valid.Count,
            rows.Count - valid.Count, valid.Sum(row => row.Parts!.Count), valid.Select(row => row.RequestCode ?? $"row{row.Row}").Distinct().Count()), draft.HospitalFileCode);
    }

    public static FrontendImportHistory ToFrontend(this IReadOnlyList<ImportHistoryItem> items) => new(items.Select(item =>
        new FrontendImportHistoryItem(item.Code, item.FileName ?? "Tạo đơn lẻ", item.CreatedBy, VietnamTime.Clock(item.CommittedAt),
            item.Total, item.Accepted, item.Rejected, item.Missions, "COMMITTED")).ToList());

    public static FrontendImportCommit ToFrontend(this ImportCommit commit) =>
        new(commit.Code, "COMMITTED", commit.FileName, commit.Accepted, commit.Rejected, commit.Missions);

    public static FrontendHospitalFiles ToFrontend(this IReadOnlyList<InboxFile> files) => new(files.Select(file =>
        new FrontendHospitalFile(file.Code, file.FileName, file.Sender ?? "Bệnh viện", VietnamTime.Clock(file.ReceivedAt), file.RowCount ?? 0,
            file.IsImported)).ToList());

    private static string Warning(ImportDraft draft) => draft.TemplateVersion switch
    {
        _ when draft.FromInbox => string.Empty,
        ExcelImportParser.CurrentTemplateVersion => string.Empty,
        { } old when old.StartsWith("RMMS-YC", StringComparison.Ordinal) =>
            $"File dùng mẫu cũ ({old}), mẫu hiện tại là {ExcelImportParser.CurrentTemplateVersion}. Danh mục có thể đã đổi.",
        _ => "File không có dấu phiên bản mẫu RMMS (sheet _RMMS). Kiểm tra kỹ từng dòng."
    };
}
