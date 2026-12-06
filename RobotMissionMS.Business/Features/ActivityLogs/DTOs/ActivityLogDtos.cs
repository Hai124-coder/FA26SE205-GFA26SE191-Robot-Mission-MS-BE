using System.ComponentModel.DataAnnotations;
using RobotMissionMS.Business.Common.DTOs;

namespace RobotMissionMS.Business.Features.ActivityLogs.DTOs;

public sealed class ActivityLogQuery
{
    public Guid? Actor { get; init; }

    /// <summary>Full name of the user, or null with System for the lines written by the system.</summary>
    [StringLength(200)]
    public string? Who { get; init; }

    public bool System { get; init; }

    /// <summary>Any of these action codes (one label of the screen can stand for several codes).</summary>
    public IReadOnlyList<string>? Actions { get; init; }

    /// <summary>Action codes whose label contains the free text Q.</summary>
    public IReadOnlyList<string>? QActions { get; init; }

    [StringLength(100)]
    public string? Action { get; init; }

    public DateTime? From { get; init; }

    public DateTime? To { get; init; }

    [StringLength(255)]
    public string? Q { get; init; }

    [Range(1, int.MaxValue)]
    public int Page { get; init; } = 1;

    [Range(1, 300)]
    public int PageSize { get; init; } = 20;
}

public sealed class ActivityLogEntryResponse
{
    public required long Id { get; init; }
    public required DateTime Timestamp { get; init; }
    public ActivityLogActorResponse? Actor { get; init; }
    public required string Action { get; init; }
    public required string TargetObject { get; init; }
    public required string Message { get; init; }
    public string? DisplayText { get; init; }

    /// <summary>TargetObject with the GUID of a row replaced by its public code (trip code, username…); "Kind:" alone when the row is gone.</summary>
    public required string Target { get; init; }
}

/// <summary>Who appears in the log (first appearance first; null is the system) and which actions it has.</summary>
public sealed record ActivityLogFacets(IReadOnlyList<string?> Actors, IReadOnlyList<string> Actions);

public sealed record OperationEventResponse(long Id, DateTime Timestamp, string? Kind, string Text);

public sealed class ActivityLogActorResponse
{
    public required Guid Id { get; init; }
    public required string Username { get; init; }
    public required string FullName { get; init; }
    public required string Role { get; init; }
}

public sealed record ActivityLogPage(PagedResponse<ActivityLogEntryResponse>? Response, ActivityLogQueryError? Error)
{
    public bool IsSuccess => Error is null;
    public static ActivityLogPage Success(PagedResponse<ActivityLogEntryResponse> response) => new(response, null);
    public static ActivityLogPage Failure(ActivityLogQueryError error) => new(null, error);
}

public sealed record ActivityLogExport(IReadOnlyList<ActivityLogEntryResponse>? Items, ActivityLogQueryError? Error)
{
    public bool IsSuccess => Error is null;
    public static ActivityLogExport Success(IReadOnlyList<ActivityLogEntryResponse> items) => new(items, null);
    public static ActivityLogExport Failure(ActivityLogQueryError error) => new(null, error);
}

public enum ActivityLogQueryError { InvalidQuery, RangeTooLarge, ExportLimitExceeded }
