using RobotMissionMS.Business.Features.Requests.Services;

namespace RobotMissionMS.Api.Imports;

/// <summary>Imported: the valid rows an earlier file has created already, by row number. HospitalFileCode tells the screen which inbox file is being checked.</summary>
public sealed record ImportDraft(string Code, string FileName, string TemplateVersion, bool FromInbox, IReadOnlyList<RequestRow> Rows,
    IReadOnlyDictionary<int, ImportedRow> Imported, string? HospitalFileCode = null);
/// <summary>When and from which file the same row was imported last.</summary>
public sealed record ImportedRow(DateTime At, string FileName);
/// <summary>Skipped: valid rows left out because an earlier file has created them already.</summary>
public sealed record ImportCommit(string Code, string FileName, int Accepted, int Skipped, int Rejected, int Missions);

/// <summary>FileName is null for a request typed in the form.</summary>
public sealed record ImportHistoryItem(string Code, string? FileName, string CreatedBy, DateTime CommittedAt, int Total, int Accepted, int Rejected, int Missions);
public sealed record InboxFile(string Code, string FileName, string? Sender, DateTime ReceivedAt, int? RowCount, bool IsImported);
