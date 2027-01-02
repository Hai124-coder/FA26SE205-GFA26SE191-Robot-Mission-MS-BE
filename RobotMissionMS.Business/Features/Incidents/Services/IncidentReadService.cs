using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Incidents.Services;

/// <summary>The incidents screen of the mock (incidents.js). An Operator sees the floor and the incidents of the whole system.</summary>
public sealed class IncidentReadService(RobotMissionDbContext db, TimeProvider? timeProvider = null) : IIncidentReadService
{
    /// <summary>The list keeps the most recent incidents; the mock shows the whole simulated day.</summary>
    private const int ListLimit = 300;
    private const string SystemName = "Hệ thống";
    private static readonly string[] FilterKeys = ["open", "ROBOT", "MISSION", "SYSTEM", "all"];
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<IncidentListResponse> GetIncidentsAsync(string? filter, string? operatorFloor, CancellationToken cancellationToken = default)
    {
        var all = await ListAsync(operatorFloor, cancellationToken);
        var key = FilterKeys.FirstOrDefault(value => value == filter?.Trim()) ?? "open";
        bool In(string tab, IncidentSummaryResponse item) => tab switch
        {
            "open" => item.Open, "all" => true, _ => DatabaseNames.Of(item.Category) == tab
        };
        var items = all.Where(item => In(key, item)).OrderBy(item => item.Open ? 0 : 1).ThenByDescending(item => item.DetectedAt).ToList();
        var oldestOpen = all.Where(item => item.Open).OrderBy(item => item.DetectedAt).FirstOrDefault();
        return new IncidentListResponse
        {
            Filter = key, Filters = FilterKeys.Select(tab => new IncidentFilterCount(tab, all.Count(item => In(tab, item)))).ToList(), Items = items,
            DefaultId = (oldestOpen ?? items.FirstOrDefault())?.Id, Stats = await StatsAsync(all, operatorFloor, cancellationToken)
        };
    }

    public async Task<IncidentStatsResponse> GetStatsAsync(string? operatorFloor, CancellationToken cancellationToken = default) =>
        await StatsAsync(await ListAsync(operatorFloor, cancellationToken), operatorFloor, cancellationToken);

    public async Task<IncidentDetailResult> GetIncidentAsync(string code, string? operatorFloor, Guid? userId, CancellationToken cancellationToken = default)
    {
        var alert = await Scope(operatorFloor).Include(value => value.Robot).Include(value => value.Zone).Include(value => value.ResolvedByUser)
            .Include(value => value.ReplacementRobot).Include(value => value.TimelineEntries).ThenInclude(value => value.ActorUser)
            .Include(value => value.AlertMissions).ThenInclude(value => value.Mission).ThenInclude(value => value.ToLocation)
            .AsSplitQuery().SingleOrDefaultAsync(value => value.AlertCode == code.Trim(), cancellationToken);
        if (alert is null) return IncidentDetailResult.Failure(IncidentReadError.NotFound);

        var summary = Summary(alert);
        var detection = IncidentFlags.Detected(alert.TimelineEntries);
        var trip = alert.TripId is { } tripId ? await db.Trips.AsNoTracking().Include(value => value.TripStops).ThenInclude(value => value.Location)
            .SingleOrDefaultAsync(value => value.Id == tripId, cancellationToken) : null;
        var pickup = trip?.TripStops.OrderBy(stop => stop.Seq).FirstOrDefault(stop => stop.Action == TripStopAction.Pickup)?.Location;
        var stopsLeft = summary.Cargo == IncidentCargoState.Route && trip is not null
            ? trip.TripStops.Where(stop => stop.Status is not (TripStopStatus.Done or TripStopStatus.Skipped)).OrderBy(stop => stop.Seq).Select(stop => stop.Location.Name).ToList() : [];
        var stopLocation = detection.StopLocation is { } stopCode
            ? await db.Locations.AsNoTracking().Where(value => value.Code == stopCode).Select(value => value.Name).FirstOrDefaultAsync(cancellationToken) : null;
        var decide = summary.Open && summary.Phase == IncidentPhase.Decide;
        var hasSpare = decide && alert.Robot is { } robot && await db.SpareRobotAsync(robot, trip, cancellationToken) is not null;
        var unsure = IncidentFlags.CargoUnsure(alert.TimelineEntries);
        var options = IncidentRules.Options(alert.AlertType, summary.Cargo, summary.AsFault, unsure);
        var cargo = decide && alert.Robot is { } lost && (unsure || !lost.IsConnected) && options.Contains(IncidentAction.AsFault)
            ? TripCargo.Of(await db.TripsWithCargo().AsNoTracking().OpenOfAsync(lost.Id, cancellationToken)) : null;
        // Only warned about its battery, the robot drives on: the cargo is what is on it now.
        var carried = summary is { Open: true, Type: "LOW_BATTERY", AsFault: false } && alert.RobotId is { } warned
            ? TripCargo.Of(await db.TripsWithCargo().AsNoTracking().OpenOfAsync(warned, cancellationToken)).State : summary.Cargo;
        var timeline = alert.TimelineEntries.Where(entry => entry.Note is not null).OrderBy(entry => entry.OccurredAt).ThenBy(entry => entry.Id)
            .Select(entry => new IncidentTimelineResponse(entry.OccurredAt, entry.Note!, entry.ActorUser?.FullName)).ToList();
        var tries = IncidentFlags.SelfTries(alert.TimelineEntries);
        var rooms = summary.Open && alert.Robot is { } standing
            ? await db.Locations.AsNoTracking().Where(value => value.ZoneId == standing.ZoneId && value.IsActive && value.RectX != null && value.RectY != null && value.RectW != null && value.RectH != null)
                .Select(value => new IncidentRoom(value.Name, value.RectX!.Value, value.RectY!.Value, value.RectW!.Value, value.RectH!.Value)).ToListAsync(cancellationToken) : [];
        return IncidentDetailResult.Success(new IncidentDetailResponse
        {
            Id = summary.Id, Type = summary.Type, Category = summary.Category, RobotCode = summary.RobotCode, Open = summary.Open, DetectedAt = summary.DetectedAt,
            Severity = summary.Severity, Phase = summary.Phase, Cargo = carried, AsFault = summary.AsFault, SelfFailed = summary.SelfFailed,
            RobotExists = alert.Robot is { DecommissionedAt: null }, RobotConnected = alert.Robot is { IsConnected: true }, ResolvedAt = alert.ResolvedAt, Resolution = alert.ResolutionNote,
            ResolvedBy = alert.ResolvedByUser?.FullName ?? (alert.Status == AlertStatus.Resolved ? SystemName : null),
            Proposal = alert.SuggestedAction, ProposalTarget = alert.SuggestedAction == IncidentAction.Reassign ? alert.ReplacementRobot?.RobotCode : null,
            ProposalTargetBattery = alert.SuggestedAction == IncidentAction.Reassign ? alert.ReplacementRobot?.Battery : null, HasSpare = hasSpare,
            Options = options,
            // While a robot incident is open: only what its trip still has to deliver. Afterwards: all it was about.
            Remaining = alert.AlertMissions.Select(link => link.Mission)
                .Where(mission => !summary.Open || alert.Category != AlertCategory.Robot || mission.TripId == alert.TripId && TripCargo.IsOpen(mission))
                .OrderBy(mission => mission.SlotNo ?? int.MaxValue).ThenBy(mission => mission.MissionCode, StringComparer.Ordinal).Select(Describe).ToList(),
            CargoUnsure = unsure,
            CargoCheck = cargo is not null && cargo.MustBeAsked(alert.Robot!, unsure)
                ? new IncidentCargoCheck(cargo.Pickup?.Name, cargo.State == IncidentCargoState.Pickup, cargo.Remaining.Select(Describe).ToList()) : null,
            StopsLeft = stopsLeft, Timeline = timeline, StopLocationCode = detection.StopLocation, StopLocationName = stopLocation, PickupName = pickup?.Name,
            HumanName = alert.AssignedToName, HumanSince = alert.AssignedAt, SelfTries = tries,
            SelfNextTryAt = summary.Phase == IncidentPhase.Self && summary.Open ? alert.CreatedAt.AddSeconds(IncidentRules.SelfSeconds * (tries + 1)) : null,
            Operators = decide ? await OperatorsAsync(userId, alert.ZoneId, cancellationToken) : [],
            HeartbeatTimeoutSeconds = await db.HeartbeatTimeoutAsync(cancellationToken), RobotX = alert.Robot?.CurrentX, RobotY = alert.Robot?.CurrentY, Rooms = rooms
        });
    }

    public async Task<IReadOnlyList<IncidentHumanMarker>> GetHumanMarkersAsync(string? floor, CancellationToken cancellationToken = default)
    {
        var rows = await db.Alerts.AsNoTracking().Where(alert => alert.Status != AlertStatus.Resolved && alert.Phase == IncidentPhase.Human && alert.Robot != null
                && (floor == null || alert.Robot.Zone.Code == floor))
            .Select(alert => new
            {
                alert.AlertCode, Floor = alert.Robot!.Zone.Code, alert.Robot.RobotCode, alert.AssignedToName, alert.CargoState,
                Pickup = alert.Trip == null ? null : alert.Trip.TripStops.Where(stop => stop.Action == TripStopAction.Pickup).Select(stop => stop.Location.Code).FirstOrDefault()
            }).OrderBy(alert => alert.AlertCode).ToListAsync(cancellationToken);
        return rows.Select(row => new IncidentHumanMarker(row.AlertCode, row.Floor, row.RobotCode, row.AssignedToName ?? string.Empty,
            row.CargoState == IncidentCargoState.Pickup ? row.Pickup : null)).ToList();
    }

    private IQueryable<Alert> Scope(string? operatorFloor)
    {
        // Alerts of the first API design have no workflow; the screen only knows the incidents of engine.js.
        var query = db.Alerts.AsNoTracking().Where(alert => alert.Phase != null);
        return operatorFloor is null ? query : query.Where(alert => alert.ZoneId == null || alert.Zone!.Code == operatorFloor);
    }

    private async Task<List<IncidentSummaryResponse>> ListAsync(string? operatorFloor, CancellationToken ct)
    {
        var alerts = await Scope(operatorFloor).Include(alert => alert.Robot).Include(alert => alert.TimelineEntries)
            .OrderByDescending(alert => alert.CreatedAt).Take(ListLimit).AsSplitQuery().ToListAsync(ct);
        return alerts.Select(Summary).ToList();
    }

    private async Task<IncidentStatsResponse> StatsAsync(IReadOnlyList<IncidentSummaryResponse> all, string? operatorFloor, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var today = VietnamTime.StartOfDay(now);
        var open = all.Where(item => item.Open).ToList();
        var raisedToday = all.Where(item => item.DetectedAt >= today).ToList();
        var codes = raisedToday.Where(item => !item.Open).Select(item => item.Id).ToList();
        var resolved = await db.Alerts.AsNoTracking().Where(alert => codes.Contains(alert.AlertCode) && alert.ResolvedAt != null)
            .Select(alert => new { alert.CreatedAt, ResolvedAt = alert.ResolvedAt!.Value, alert.ResolvedByUserId }).ToListAsync(ct);
        var byOperator = resolved.Where(alert => alert.ResolvedByUserId is not null).Select(alert => (alert.ResolvedAt - alert.CreatedAt).TotalSeconds).ToList();
        var human = db.Missions.AsNoTracking().Where(mission => mission.Status == MissionStatus.CompletedByHuman && mission.CompletedAt >= today);
        if (operatorFloor is not null) human = human.Where(mission => mission.Zone.Code == operatorFloor);
        return new IncidentStatsResponse
        {
            Open = open.Count, OldestOpenSeconds = open.Count == 0 ? null : (int)Math.Round((now - open.Min(item => item.DetectedAt)).TotalSeconds),
            Resolved = codes.Count, ByOperator = byOperator.Count, Auto = resolved.Count - byOperator.Count,
            AvgOperatorSeconds = byOperator.Count == 0 ? null : byOperator.Average(), DeliveredByHuman = await human.CountAsync(ct), Total = raisedToday.Count
        };
    }

    /// <summary>Operators who can be sent: those of the incident's floor (all of them for a system incident without a floor).</summary>
    private async Task<IReadOnlyList<IncidentOperatorResponse>> OperatorsAsync(Guid? userId, Guid? zoneId, CancellationToken ct)
    {
        var operators = await db.Users.AsNoTracking().Where(user => user.Role.Name == "OPERATOR" && user.IsActive && user.DeletedAt == null && (zoneId == null || user.ZoneId == zoneId))
            .OrderBy(user => user.CreatedAt).Select(user => new { user.Id, user.FullName }).ToListAsync(ct);
        var busy = await db.Alerts.AsNoTracking().Where(alert => alert.Status != AlertStatus.Resolved && alert.Phase == IncidentPhase.Human && alert.AssignedToName != null)
            .GroupBy(alert => alert.AssignedToName!).Select(group => new { Name = group.Key, Count = group.Count() }).ToDictionaryAsync(group => group.Name, group => group.Count, ct);
        return operators.Select(user => new IncidentOperatorResponse(user.FullName, busy.GetValueOrDefault(user.FullName), user.Id == userId)).ToList();
    }

    private static IncidentMissionResponse Describe(Mission mission) =>
        new(mission.MissionCode, mission.ToLocation?.Name, mission.Priority, mission.SlotNo, mission.ItemNameSnapshot, mission.Quantity, mission.UnitSnapshot);

    private static IncidentSummaryResponse Summary(Alert alert)
    {
        var selfFailed = IncidentFlags.SelfFailed(alert.TimelineEntries);
        return new IncidentSummaryResponse
        {
            Id = alert.AlertCode, Type = alert.AlertType, Category = alert.Category, RobotCode = alert.Robot?.RobotCode, Open = alert.Status != AlertStatus.Resolved,
            DetectedAt = alert.CreatedAt, Severity = IncidentRules.Severity(alert.AlertType, selfFailed),
            Phase = alert.Status == AlertStatus.Resolved ? IncidentPhase.Done : alert.Phase ?? IncidentPhase.Decide, Cargo = alert.CargoState ?? IncidentCargoState.None,
            AsFault = IncidentFlags.AsFault(alert.TimelineEntries), SelfFailed = selfFailed
        };
    }
}
