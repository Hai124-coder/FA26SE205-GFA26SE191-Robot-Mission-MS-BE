using RobotMissionMS.Business.Features.Requests.Services;

namespace RobotMissionMS.Api.Imports;

/// <summary>HospitalFileCode tells the screen which inbox file is being checked.</summary>
public sealed record ImportDraft(string Code, string FileName, string TemplateVersion, bool FromInbox, IReadOnlyList<RequestRow> Rows, string? HospitalFileCode = null);
public sealed record ImportCommit(string Code, string FileName, int Accepted, int Rejected, int Missions);

/// <summary>FileName is null for a request typed in the form.</summary>
public sealed record ImportHistoryItem(string Code, string? FileName, string CreatedBy, DateTime CommittedAt, int Total, int Accepted, int Rejected, int Missions);
public sealed record InboxFile(string Code, string FileName, string? Sender, DateTime ReceivedAt, int? RowCount, bool IsImported);
