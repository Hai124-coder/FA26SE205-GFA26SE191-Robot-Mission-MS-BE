using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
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
        if (query.From is { } from) logs = logs.Where(log => log.Timestamp >= from);
        if (query.To is { } to) logs = logs.Where(log => log.Timestamp < EndExclusive(to));
        if (!string.IsNullOrWhiteSpace(query.Q))
        {
            var term = query.Q.Trim().ToUpperInvariant();
            var labelled = query.QActions ?? [];
            logs = logs.Where(log => log.Action.ToUpper().Contains(term) || labelled.Contains(log.Action)
                || log.TargetObject.ToUpper().Contains(term) || (log.DisplayText != null && log.DisplayText.ToUpper().Contains(term))
                || (log.User != null && (log.User.Username.ToUpper().Contains(term) || log.User.FullName.ToUpper().Contains(term))));
        }
        return logs;
    }

    private static ActivityLogQueryError? Validate(ActivityLogQuery query)
    {
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, true)
            || (query.From is { } from && query.To is { } to && from > to))
            return ActivityLogQueryError.InvalidQuery;
        if (query.From is { } start && query.To is { } end && EndExclusive(end) - start > TimeSpan.FromDays(93))
            return ActivityLogQueryError.RangeTooLarge;
        return null;
    }

    private static DateTime EndExclusive(DateTime value) => value.TimeOfDay == TimeSpan.Zero ? value.Date.AddDays(1) : value;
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
        async Task Add<T>(string kind, IQueryable<T> rows, Func<T, Guid> id, Func<T, string> code)
        {
            if (!wanted.ContainsKey(kind)) return;
            foreach (var row in await rows.ToListAsync(cancellationToken)) codes[(kind, id(row))] = code(row);
        }
        List<Guid> Ids(string kind) => wanted.GetValueOrDefault(kind) ?? [];
        var users = Ids("User");
        await Add("User", db.Users.AsNoTracking().Where(x => users.Contains(x.Id)).Select(x => new { x.Id, x.Username }), x => x.Id, x => x.Username);
        var robots = Ids("Robot");
        await Add("Robot", db.Robots.AsNoTracking().Where(x => robots.Contains(x.Id)).Select(x => new { x.Id, x.RobotCode }), x => x.Id, x => x.RobotCode);
        var types = Ids("RobotType");
        await Add("RobotType", db.RobotTypes.AsNoTracking().Where(x => types.Contains(x.Id)).Select(x => new { x.Id, x.TypeCode }), x => x.Id, x => x.TypeCode);
        var trips = Ids("Trip");
        await Add("Trip", db.Trips.AsNoTracking().Where(x => trips.Contains(x.Id)).Select(x => new { x.Id, x.TripCode }), x => x.Id, x => x.TripCode);
        var missions = Ids("Mission");
        await Add("Mission", db.Missions.AsNoTracking().Where(x => missions.Contains(x.Id)).Select(x => new { x.Id, x.MissionCode }), x => x.Id, x => x.MissionCode);
        var plans = Ids("DispatchPlan");
        await Add("DispatchPlan", db.DispatchPlans.AsNoTracking().Where(x => plans.Contains(x.Id)).Select(x => new { x.Id, x.Zone.Code }), x => x.Id, x => x.Code);
        var zones = Ids("Zone");
        await Add("Zone", db.Zones.AsNoTracking().Where(x => zones.Contains(x.Id)).Select(x => new { x.Id, x.Code }), x => x.Id, x => x.Code);
        var schedules = Ids("Schedule");
        await Add("Schedule", db.MissionSchedules.AsNoTracking().Where(x => schedules.Contains(x.Id)).Select(x => new { x.Id, x.Name }), x => x.Id, x => x.Name);
        var runs = Ids("ScheduleRun");
        await Add("ScheduleRun", db.MissionScheduleRuns.AsNoTracking().Where(x => runs.Contains(x.Id)).Select(x => new { x.Id, x.Schedule.Name }), x => x.Id, x => x.Name);
        var sessions = Ids("ChargingSession");
        await Add("ChargingSession", db.ChargingSessions.AsNoTracking().Where(x => sessions.Contains(x.Id)).Select(x => new { x.Id, x.Robot.RobotCode }),
            x => x.Id, x => x.RobotCode);
        var stations = Ids("ChargingStation");
        await Add("ChargingStation", db.ChargingStations.AsNoTracking().Where(x => stations.Contains(x.Id)).Select(x => new { x.Id, x.Location.Code }),
            x => x.Id, x => x.Code);
        var batches = Ids("Batch");
        await Add("Batch", db.Batches.AsNoTracking().Where(x => batches.Contains(x.Id)).Select(x => new { x.Id, x.BatchCode }), x => x.Id, x => x.BatchCode);
        var requests = Ids("Request");
        await Add("Request", db.Requests.AsNoTracking().Where(x => requests.Contains(x.Id)).Select(x => new { x.Id, x.RequestCode }), x => x.Id, x => x.RequestCode);
        var commands = Ids("RobotCommandOutbox");
        await Add("RobotCommandOutbox", db.RobotCommandOutbox.AsNoTracking().Where(x => commands.Contains(x.Id))
            .Select(x => new { x.Id, x.Robot.RobotCode, x.CommandType }), x => x.Id, x => $"{x.RobotCode} {x.CommandType}");
        return codes;
    }
}
