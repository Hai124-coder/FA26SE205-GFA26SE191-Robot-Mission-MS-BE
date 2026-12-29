using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.ActivityLogs.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.ActivityLogs.Services;

public sealed class ActivityLogService(RobotMissionDbContext db) : IActivityLogService
{
    private const int ExportLimit = 50_000;
    private const int EventLimit = 60;

    /// <summary>A token refresh every few minutes says nothing to the reader of the log.</summary>
    private static readonly string[] Hidden = ["AUTH_REFRESH"];

    /// <summary>LIKE pattern of a target that holds an ID ("Mission:{id}"); the ID starts right after the colon.</summary>
    private const string WithId = "%:________-____-____-____-____________%";
    private const int IdLength = 36;

    private sealed class CodedRow
    {
        public Guid Id { get; init; }
        public string Code { get; init; } = "";
    }

    /// <summary>
    /// The public code of everything a line can be about. The screen shows this code instead of the ID and the search looks in it,
    /// so a kind that is added here is both shown and found.
    /// </summary>
    private Dictionary<string, IQueryable<CodedRow>> Coded => new()
    {
        ["User"] = db.Users.Select(x => new CodedRow { Id = x.Id, Code = x.Username }),
        ["Robot"] = db.Robots.Select(x => new CodedRow { Id = x.Id, Code = x.RobotCode }),
        ["RobotType"] = db.RobotTypes.Select(x => new CodedRow { Id = x.Id, Code = x.TypeCode }),
        ["Trip"] = db.Trips.Select(x => new CodedRow { Id = x.Id, Code = x.TripCode }),
        ["Mission"] = db.Missions.Select(x => new CodedRow { Id = x.Id, Code = x.MissionCode }),
        ["DispatchPlan"] = db.DispatchPlans.Select(x => new CodedRow { Id = x.Id, Code = x.Zone.Code }),
        ["Zone"] = db.Zones.Select(x => new CodedRow { Id = x.Id, Code = x.Code }),
        ["Schedule"] = db.MissionSchedules.Select(x => new CodedRow { Id = x.Id, Code = x.Name }),
        ["ScheduleRun"] = db.MissionScheduleRuns.Select(x => new CodedRow { Id = x.Id, Code = x.Schedule.Name }),
        ["ChargingSession"] = db.ChargingSessions.Select(x => new CodedRow { Id = x.Id, Code = x.Robot.RobotCode }),
        ["ChargingStation"] = db.ChargingStations.Select(x => new CodedRow { Id = x.Id, Code = x.Location.Code }),
        ["Batch"] = db.Batches.Select(x => new CodedRow { Id = x.Id, Code = x.BatchCode }),
        ["Request"] = db.Requests.Select(x => new CodedRow { Id = x.Id, Code = x.RequestCode }),
        ["RobotCommandOutbox"] = db.RobotCommandOutbox.Select(x => new CodedRow { Id = x.Id, Code = x.Robot.RobotCode + " " + x.CommandType })
    };

    public async Task<ActivityLogPage> GetAsync(ActivityLogQuery query, CancellationToken cancellationToken = default)
    {
        var error = Validate(query);
        if (error is not null) return ActivityLogPage.Failure(error.Value);

        var logs = ApplyFilters(query);
        var total = await logs.CountAsync(cancellationToken);
        var items = await logs.Include(log => log.User).ThenInclude(user => user!.Role)
            .OrderByDescending(log => log.Timestamp).ThenByDescending(log => log.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return ActivityLogPage.Success(new PagedResponse<ActivityLogEntryResponse>
        {
            Items = await ToResponsesAsync(items, cancellationToken),
            Page = query.Page,
            PageSize = query.PageSize,
            Total = total
        });
    }

    public async Task<IReadOnlyList<OperationEventResponse>> GetEventsAsync(string? floor, DateTime? since, CancellationToken cancellationToken = default)
    {
        // Lines without a floor are about the system or about accounts; they stay in the activity log screen.
        var logs = db.ActivityLogs.AsNoTracking().Where(log => log.DisplayText != null && log.ZoneId != null);
        if (floor is not null) logs = logs.Where(log => log.Zone!.Code == floor);
        if (since is { } from) logs = logs.Where(log => log.Timestamp > from);
        return await logs.OrderByDescending(log => log.Timestamp).ThenByDescending(log => log.Id).Take(EventLimit)
            .Select(log => new OperationEventResponse(log.Id, log.Timestamp, log.EventKind, log.DisplayText!)).ToListAsync(cancellationToken);
    }

    public async Task<ActivityLogExport> ExportAsync(ActivityLogQuery query, CancellationToken cancellationToken = default)
    {
        var error = Validate(query);
        if (error is not null) return ActivityLogExport.Failure(error.Value);

        var logs = await ApplyFilters(query).Include(log => log.User).ThenInclude(user => user!.Role)
            .OrderByDescending(log => log.Timestamp).ThenByDescending(log => log.Id)
            .Take(ExportLimit + 1).ToListAsync(cancellationToken);
        if (logs.Count > ExportLimit) return ActivityLogExport.Failure(ActivityLogQueryError.ExportLimitExceeded);
        return ActivityLogExport.Success(await ToResponsesAsync(logs, cancellationToken));
    }

    public async Task<ActivityLogFacets> GetFacetsAsync(CancellationToken cancellationToken = default)
    {
        var logs = db.ActivityLogs.AsNoTracking().Where(log => !Hidden.Contains(log.Action));
        var actors = await logs.GroupBy(log => log.UserId).Select(group => new { group.Key, First = group.Min(log => log.Timestamp) })
            .OrderBy(group => group.First).ToListAsync(cancellationToken);
        var ids = actors.Where(actor => actor.Key != null).Select(actor => actor.Key!.Value).ToList();
        var names = await db.Users.AsNoTracking().Where(user => ids.Contains(user.Id)).ToDictionaryAsync(user => user.Id, user => user.FullName, cancellationToken);
        var actions = await logs.Select(log => log.Action).Distinct().ToListAsync(cancellationToken);
        return new ActivityLogFacets(actors.Select(actor => actor.Key is { } id ? names.GetValueOrDefault(id) : null).Distinct().ToList(), actions);
    }

    private IQueryable<ActivityLog> ApplyFilters(ActivityLogQuery query)
    {
        var logs = db.ActivityLogs.AsNoTracking().Where(log => !Hidden.Contains(log.Action));
        if (query.Actor is { } actor) logs = logs.Where(log => log.UserId == actor);
        if (query.System) logs = logs.Where(log => log.UserId == null);
        else if (!string.IsNullOrWhiteSpace(query.Who)) logs = logs.Where(log => log.User != null && log.User.FullName == query.Who.Trim());
        if (query.Actions is { } codes) logs = logs.Where(log => codes.Contains(log.Action));
        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            var action = query.Action.Trim().ToUpperInvariant();
            logs = logs.Where(log => log.Action.ToUpper() == action);
        }
        if (query.From is { } from) logs = logs.Where(log => log.Timestamp >= VietnamTime.RangeStart(from));
        if (query.To is { } to) logs = logs.Where(log => log.Timestamp < VietnamTime.RangeEnd(to));
        if (!string.IsNullOrWhiteSpace(query.Q))
        {
            var term = query.Q.Trim().ToUpperInvariant();
            var labelled = query.QActions ?? [];
            var about = TargetsWithCode(term);
            var partOfAnId = term.All(letter => char.IsAsciiHexDigit(letter) || letter == '-'); // "A1" is in many IDs, and the screen hides them
            logs = logs.Where(log => log.Action.ToUpper().Contains(term) || labelled.Contains(log.Action)
                || about.Contains(log.TargetObject.Substring(0, log.TargetObject.IndexOf(":") + 1 + IdLength))
                || (log.TargetObject.ToUpper().Contains(term) && !(partOfAnId && EF.Functions.Like(log.TargetObject, WithId)))
                || (log.DisplayText != null && log.DisplayText.ToUpper().Contains(term))
                || (log.User != null && (log.User.Username.ToUpper().Contains(term) || log.User.FullName.ToUpper().Contains(term))));
        }
        return logs;
    }

    /// <summary>"Mission:{id}" of every row whose public code contains the text (in upper case).</summary>
    private IQueryable<string> TargetsWithCode(string term) => Coded
        .Select(kind => kind.Value.Where(row => row.Code.ToUpper().Contains(term)).Select(row => kind.Key + ":" + row.Id.ToString()))
        .Aggregate((all, next) => all.Concat(next));

    private static ActivityLogQueryError? Validate(ActivityLogQuery query)
    {
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, true)
            || (query.From is { } from && query.To is { } to && from > to))
            return ActivityLogQueryError.InvalidQuery;
        if (query.From is { } start && query.To is { } end && VietnamTime.RangeEnd(end) - VietnamTime.RangeStart(start) > TimeSpan.FromDays(93))
            return ActivityLogQueryError.RangeTooLarge;
        return null;
    }

    private async Task<IReadOnlyList<ActivityLogEntryResponse>> ToResponsesAsync(IReadOnlyList<ActivityLog> logs, CancellationToken cancellationToken)
    {
        var codes = await CodesAsync(logs.Where(log => log.DisplayText == null).Select(log => log.TargetObject).ToList(), cancellationToken);
        return logs.Select(log => new ActivityLogEntryResponse
        {
            Id = log.Id,
            Timestamp = log.Timestamp,
            Actor = log.User is null ? null : new ActivityLogActorResponse
                { Id = log.User.Id, Username = log.User.Username, FullName = log.User.FullName, Role = log.User.Role.Name },
            Action = log.Action,
            TargetObject = log.TargetObject,
            Message = $"{log.Action} – {log.TargetObject}",
            DisplayText = log.DisplayText,
            Target = Readable(log.TargetObject, codes)
        }).ToList();
    }

    // "Trip:{guid};Active:True" → "Trip:CH-0012;Active:True"; a GUID that is no longer found is dropped.
    private static string Readable(string target, IReadOnlyDictionary<(string, Guid), string> codes) => string.Join(';', target.Split(';').Select(part =>
    {
        var colon = part.IndexOf(':');
        if (colon < 0 || !Guid.TryParse(part[(colon + 1)..], out var id)) return part;
        var kind = part[..colon];
        return codes.TryGetValue((kind, id), out var code) ? $"{kind}:{code}" : $"{kind}:";
    }));

    private async Task<IReadOnlyDictionary<(string, Guid), string>> CodesAsync(IReadOnlyList<string> targets, CancellationToken cancellationToken)
    {
        var wanted = targets.SelectMany(target => target.Split(';')).Select(part => part.Split(':', 2)).Where(part => part.Length == 2)
            .Select(part => (Kind: part[0], Ok: Guid.TryParse(part[1], out var id), Id: id)).Where(part => part.Ok).GroupBy(part => part.Kind)
            .ToDictionary(group => group.Key, group => group.Select(part => part.Id).Distinct().ToList());
        var codes = new Dictionary<(string, Guid), string>();
        foreach (var (kind, rows) in Coded)
            if (wanted.GetValueOrDefault(kind) is { } ids)
                foreach (var row in await rows.Where(row => ids.Contains(row.Id)).ToListAsync(cancellationToken)) codes[(kind, row.Id)] = row.Code;
        return codes;
    }
}
