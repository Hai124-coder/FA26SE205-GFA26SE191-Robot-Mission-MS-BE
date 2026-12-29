using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Incidents.Services;

/// <summary>raiseIncident, raiseAlert, resolve, incMis, asFault, selfTick and simConn of engine.js on the database.</summary>
public sealed class IncidentCommandService(RobotMissionDbContext db, TimeProvider? timeProvider = null, ITripExecutionService? tripExecution = null,
    IPlanCommandService? plans = null, IChargingSessionService? charging = null, IMissionRealtimePublisher? missionRealtime = null,
    ITripRealtimePublisher? tripRealtime = null, IActivityRealtimePublisher? activityRealtime = null, IIncidentRealtimePublisher? incidentRealtime = null,
    IToastPublisher? toasts = null) : IIncidentCommandService
{
    private const string SystemName = "Hệ thống";
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public Task<IncidentCommandResult> RaiseAsync(RaiseIncidentRequest request, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => RaiseOnceAsync(request, cancellationToken), cancellationToken);

    private async Task<IncidentCommandResult> RaiseOnceAsync(RaiseIncidentRequest request, CancellationToken cancellationToken)
    {
        if (!IncidentRules.IsKnown(request.Type)) return IncidentCommandResult.Failure(IncidentCommandError.InvalidRequest);
        var work = await StartAsync(request.ActorUserId, cancellationToken);
        await using var transaction = await BeginAsync(cancellationToken);
        // One open AI_DOWN and one BROKER_DOWN at a time.
        if (request.Type is "AI_DOWN" or "BROKER_DOWN" && await OpenAsync(request.Type, null, cancellationToken) is { } open)
            return IncidentCommandResult.Success(open, work.Messages);
        var robot = request.RobotId is { } robotId ? await db.LockRobotAsync(robotId, cancellationToken) : null;
        if (request.RobotId is not null && robot is null) return IncidentCommandResult.Failure(IncidentCommandError.RobotNotFound);
        if (request.SkipIfOpen && robot is not null && await OpenAsync(request.Type, robot.Id, cancellationToken) is { } same)
            return IncidentCommandResult.Success(same, work.Messages);

        var type = request.Type;
        var self = request.SelfFixSucceeds is not null && robot is not null;
        var trip = robot is null ? null : await ActiveTripAsync(robot.Id, cancellationToken);
        var alert = new Alert
        {
            Id = Guid.NewGuid(), AlertType = type, Category = IncidentRules.Category(type), Severity = IncidentRules.Severity(type), Status = AlertStatus.Open,
            Phase = self ? IncidentPhase.Self : IncidentPhase.Decide, ZoneId = robot?.ZoneId ?? request.ZoneId, RobotId = robot?.Id, TripId = trip?.Id,
            ScenarioCode = request.ScenarioCode, CreatedAt = work.Now, Message = string.Empty
        };
        var item = new Case(alert) { Robot = robot, Trip = trip, AsFault = request.AsFault, Unsure = request.CargoUnsure };
        if (request.Alert)
        {
            alert.CargoState = request.Cargo ?? IncidentCargoState.None;
            item.Remaining = request.MissionIds is { Count: > 0 } ids ? await MissionsAsync(ids, cancellationToken) : [];
            item.Pickup = trip is null ? null : PickupStop(trip)?.Location;
            if (request.ClosedTripId is { } closedTrip) TakeBack(item, closedTrip, request.Slots, work);
        }
        else TakeCargo(item);
        if (request.StopRobot && robot is not null) Halt(robot, work);
        if (request.RobotError && robot is not null)
        {
            robot.State = RobotState.Error;
            work.Robots.Add(robot.RobotCode);
        }

        var name = IncidentRules.TypeName(type);
        alert.Message = request.Alert ? $"Phát hiện: {name}{(request.Why is { } why ? " · " + why : string.Empty)}"
            : $"Phát hiện: {name} ({IncidentRules.SeverityName(alert.Severity)}), tạo cảnh báo";
        db.Alerts.Add(alert);
        var detection = new IncidentFlags.Detection(request.StopLocationCode, request.SelfFixSucceeds, request.AsFault ? true : null, request.CargoUnsure ? true : null);
        // engine.js keeps no timeline for AI_DOWN (aiDownIncident).
        Note(alert, IncidentTimelineEventType.Detected, type == "AI_DOWN" ? null : alert.Message, work, toPhase: alert.Phase, payload: IncidentFlags.Payload(detection));
        LinkMissions(alert, item.Remaining, work.Now);
        await db.SaveChangesAsync(cancellationToken);

        var code = alert.AlertCode;
        var robotCode = robot?.RobotCode;
        if (type == "AI_DOWN")
        {
            alert.SuggestedAction = IncidentAction.Notify;
            Audit(work, alert, "INCIDENT_RAISED");
        }
        else if (request.Alert)
        {
            alert.SuggestedAction = request.Proposal ?? IncidentAction.Notify;
            Note(alert, IncidentTimelineEventType.Suggested, $"Đề xuất: {IncidentRules.ActionLabel(type, alert.SuggestedAction.Value)}", work, action: alert.SuggestedAction);
            Audit(work, alert, "INCIDENT_ALERT");
            work.Toast($"{code}: {name}{(robotCode is null ? string.Empty : " · " + robotCode)}",
                alert.Severity == AlertSeverity.Critical || alert.Category == AlertCategory.System ? "crit" : string.Empty);
        }
        else if (self)
        {
            if (!request.StopRobot && !request.RobotStopped) Halt(robot!, work, error: false);
            Note(alert, IncidentTimelineEventType.Suggested, $"{robotCode} dừng lại và tự xử lý (tối đa {IncidentRules.SelfMax} lần)", work);
            Audit(work, alert, "INCIDENT_SELF_FIXING");
            work.Toast($"{robotCode}: {name.ToLowerInvariant()}, robot đang tự xử lý");
        }
        else
        {
            var target = await ProposeAsync(item, cancellationToken, request.IgnoreSpare);
            Note(alert, IncidentTimelineEventType.Suggested, $"Policy đề xuất: {IncidentRules.ActionLabel(type, alert.SuggestedAction!.Value)}{(target is null ? string.Empty : " → " + target.RobotCode)}",
                work, action: alert.SuggestedAction);
            Audit(work, alert, "INCIDENT_RAISED");
            work.Toast($"Sự cố {code}: {robotCode}, {name.ToLowerInvariant()}", "crit");
            await PostProposeAsync(item, work, cancellationToken);
        }
        foreach (var text in request.Notes ?? []) Note(alert, IncidentTimelineEventType.Suggested, text, work);
        await FinishAsync(transaction, item, work, created: true, cancellationToken);
        return IncidentCommandResult.Success(code, work.Messages);
    }

    public Task<IncidentCommandResult> ApplyActionAsync(string code, Guid actorUserId, string floor, ApplyIncidentActionRequest request, CancellationToken cancellationToken = default) =>
        db.RetryOnConflictAsync(() => ApplyActionOnceAsync(code, actorUserId, floor, request, cancellationToken), cancellationToken);

    private async Task<IncidentCommandResult> ApplyActionOnceAsync(string code, Guid actorUserId, string floor, ApplyIncidentActionRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code) || actorUserId == Guid.Empty) return IncidentCommandResult.Failure(IncidentCommandError.InvalidRequest);
        var work = await StartAsync(actorUserId, cancellationToken);
        await using var transaction = await BeginAsync(cancellationToken);
        var item = await LoadAsync(code.Trim(), cancellationToken);
        if (item is null) return IncidentCommandResult.Failure(IncidentCommandError.NotFound);
        var alert = item.Alert;
        if (alert.Zone is { } zone && !string.Equals(zone.Code, floor.Trim(), StringComparison.OrdinalIgnoreCase)) return IncidentCommandResult.Failure(IncidentCommandError.FloorForbidden);
        if (alert.Status == AlertStatus.Resolved) return IncidentCommandResult.Failure(IncidentCommandError.Closed);
        var known = IncidentRules.TryAction(request.Action, out var action);
        var phase = alert.Phase ?? IncidentPhase.Decide;

        IncidentCommandError? error;
        if (known && action == IncidentAction.HumanDone)
        {
            if (phase != IncidentPhase.Human) return IncidentCommandResult.Failure(IncidentCommandError.NotHumanPhase);
            if (!TryAfter(request.After, out var after)) return IncidentCommandResult.Failure(IncidentCommandError.InvalidRequest);
            error = await HumanDoneAsync(item, work, after, cancellationToken);
        }
        else if (phase != IncidentPhase.Decide) return IncidentCommandResult.Failure(IncidentCommandError.NotDecidePhase);
        else
        {
            var proposal = alert.SuggestedAction ?? IncidentAction.Notify;
            if (known && (action == IncidentAction.Accept || action == proposal)) error = await AcceptAsync(item, work, proposal, request, cancellationToken);
            else if (known && IncidentRules.Options(alert.AlertType, Cargo(alert), item.AsFault, item.Unsure).Contains(action)) error = await OtherAsync(item, work, action, request, cancellationToken);
            else if (known && action == IncidentAction.Fail) error = await ResolveAsync(item, work, IncidentAction.Fail, cancellationToken, reason: request.Reason?.Trim() is { Length: > 0 } reason ? reason : "Khác");
            else return IncidentCommandResult.Failure(IncidentCommandError.ActionNotAllowed);
        }
        if (error is not null) return IncidentCommandResult.Failure(error.Value);
        await FinishAsync(transaction, item, work, created: false, cancellationToken);
        return IncidentCommandResult.Success(alert.AlertCode, work.Messages);
    }

    public async Task RobotReconnectedAsync(Guid robotId, CancellationToken cancellationToken = default)
    {
        var codes = await db.Alerts.AsNoTracking().Where(alert => alert.RobotId == robotId && alert.Category == AlertCategory.Robot && alert.Status != AlertStatus.Resolved
            && alert.Phase != IncidentPhase.Self).OrderBy(alert => alert.CreatedAt).Select(alert => alert.AlertCode).ToListAsync(cancellationToken);
        db.ChangeTracker.Clear();
        foreach (var code in codes)
            await ChangeAsync(code, async (item, work) =>
            {
                if (item.Alert.Status == AlertStatus.Resolved) return false;
                // Chosen to be handled as a broken robot: the Operator finishes it, the robot no longer runs the trip.
                if (item.AsFault || item.Alert.Phase == IncidentPhase.Human) return await BackAsync(item, work, cancellationToken);
                if (item.Alert.AlertType != "DISCONNECTED") return false;
                Close(item, work, "Robot kết nối lại, tiếp tục chuyến", IncidentAction.WaitConn, "Robot kết nối lại, tự đóng sự cố");
                return true;
            }, cancellationToken);
    }

    /// <summary>
    /// What the system does to one open incident by itself, in a transaction of its own. <paramref name="change"/> returns false when there is
    /// nothing to save.
    /// </summary>
    private async Task<bool> ChangeAsync(string code, Func<Case, Work, Task<bool>> change, CancellationToken ct)
    {
        var changed = await db.RetryOnConflictAsync(async () =>
        {
            var work = await StartAsync(null, ct);
            await using var transaction = await BeginAsync(ct);
            var item = await LoadAsync(code, ct);
            if (item is null || !await change(item, work)) return false;
            await FinishAsync(transaction, item, work, created: false, ct);
            return true;
        }, ct);
        db.ChangeTracker.Clear();
        return changed;
    }

    /// <summary>
    /// The robot went on with its order while it had no connection, and what it did is on its trip by now: the cargo is taken again, so nobody is
    /// sent for something already delivered. False when nothing changed.
    /// </summary>
    private async Task<bool> BackAsync(Case item, Work work, CancellationToken ct)
    {
        var alert = item.Alert;
        if (item.Robot is not { } robot || alert.TripId is null) return false;
        var before = alert.CargoState;
        var stop = false;
        if (item.Trip is not null)
        {
            TakeCargo(item);
            LinkMissions(alert, item.Remaining, work.Now);
            // It has to stand still for whoever comes, and the outbox no longer repeats an old STOP.
            stop = item.AsFault && !await db.IsOnItsWayAsync(robot.Id, "STOP", work.Now, ct, alert.CreatedAt);
            if (stop) Command(robot, "STOP", work);
        }
        // It finished its trip on the way. Cargo taken back from a closed trip is still on the robot.
        else if (item.Remaining.Count == 0) alert.CargoState = IncidentCargoState.None;

        var changed = alert.CargoState != before;
        var news = before == IncidentCargoState.Route ? changed ? "đã đi hết các điểm" : null : string.Join("; ", new[]
        {
            Codes(MissionStatus.Completed) is { Length: > 0 } delivered ? $"đã giao {delivered} (cảm biến báo ngăn trống)" : null,
            Codes(MissionStatus.DeliveryFailed) is { Length: > 0 } failed ? $"khoa chưa nhận {failed}, hàng còn trong robot" : null,
            before == IncidentCargoState.Pickup && alert.CargoState == IncidentCargoState.Onboard ? "đã lấy hàng, hàng đang trong robot" : null
        }.OfType<string>());
        var text = $"{robot.RobotCode} có mạng lại, vẫn xử lý như robot hỏng{(string.IsNullOrEmpty(news) ? string.Empty : $". Trong lúc mất mạng robot {news}")}";
        var said = string.IsNullOrEmpty(news) && alert.AlertType != "DISCONNECTED" || alert.TimelineEntries.Any(entry => entry.Note == text);
        if (!said) Note(alert, IncidentTimelineEventType.Suggested, text, work);
        if (changed && alert.Phase == IncidentPhase.Decide)
        {
            await SuggestAsync(item, work, ct);
            await PostProposeAsync(item, work, ct);
        }
        return stop || changed || !said;

        string Codes(MissionStatus status) => string.Join(", ", item.Linked.Where(mission => mission.Status == status && mission.TripId == alert.TripId).Select(mission => mission.MissionCode));
    }

    public async Task AiRecoveredAsync(CancellationToken cancellationToken = default)
    {
        var codes = await db.Alerts.AsNoTracking().Where(alert => alert.AlertType == "AI_DOWN" && alert.Status != AlertStatus.Resolved)
            .Select(alert => alert.AlertCode).ToListAsync(cancellationToken);
        foreach (var code in codes)
            await ChangeAsync(code, (item, work) =>
            {
                if (item.Alert.Status == AlertStatus.Resolved) return Task.FromResult(false);
                Close(item, work, "AI dispatcher hoạt động lại, kế hoạch dùng AI", IncidentAction.Notify, "AI dispatcher phản hồi lại, tự đóng sự cố");
                return Task.FromResult(true);
            }, cancellationToken);
    }

    public async Task AdvanceSelfFixAsync(CancellationToken cancellationToken = default)
    {
        var codes = await db.Alerts.AsNoTracking().Where(alert => alert.Status != AlertStatus.Resolved && alert.Phase == IncidentPhase.Self)
            .Select(alert => alert.AlertCode).ToListAsync(cancellationToken);
        foreach (var code in codes)
            await ChangeAsync(code, async (item, work) =>
                item.Alert.Phase == IncidentPhase.Self && item.Alert.Status != AlertStatus.Resolved && await SelfTryAsync(item, work, cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<string>> CloseBySystemAsync(Guid robotId, string type, string resolution, string? timeline = null, CancellationToken cancellationToken = default) =>
        CloseOpenAsync(robotId, type, (item, work) => { Close(item, work, resolution, null, timeline); return Task.CompletedTask; }, cancellationToken);

    public Task<IReadOnlyList<string>> PickupAbandonedAsync(Guid robotId, CancellationToken cancellationToken = default) =>
        CloseOpenAsync(robotId, "PICKUP_SHORT", (item, work) =>
        {
            var pickup = item.Trip is null ? null : PickupStop(item.Trip);
            var codes = string.Join(", ", item.Remaining.Select(mission => mission.MissionCode));
            if (item.Robot is null || pickup is null || pickup.Status == TripStopStatus.Done) Close(item, work, "Robot đã rời điểm lấy", null);
            else
            {
                Close(item, work, $"Operator không phản hồi, robot đi với phần đã có; {codes} về hàng chờ (RESCHEDULED)", null);
                GoPartial(item, work, pickup);
            }
            return Task.CompletedTask;
        }, cancellationToken);

    public async Task RobotClearedAsync(Guid robotId, string error, CancellationToken cancellationToken = default)
    {
        var types = IncidentRules.SelfTypes.ToList();
        var codes = await db.Alerts.AsNoTracking().Where(alert => alert.RobotId == robotId && alert.Status != AlertStatus.Resolved && types.Contains(alert.AlertType)
            && (alert.Phase == IncidentPhase.Self || alert.Phase == IncidentPhase.Decide)).Select(alert => alert.AlertCode).ToListAsync(cancellationToken);
        foreach (var code in codes)
            await ChangeAsync(code, (item, work) =>
            {
                var what = IncidentRules.TypeName(item.Alert.AlertType).ToLowerInvariant();
                // The tries were used up, but the way is clear before anybody acted: the robot is on its way again.
                if (item.Alert.Phase == IncidentPhase.Decide && item.Robot is { } robot)
                {
                    Command(robot, "RESUME", work);
                    if (robot.State == RobotState.Error) robot.State = item.Trip is null ? RobotState.Available : RobotState.OnTrip;
                    work.Robots.Add(robot.RobotCode);
                    Close(item, work, $"{robot.RobotCode} báo đã hết {what}, tiếp tục chuyến", null);
                    return Task.FromResult(true);
                }
                if (item.Alert.Phase != IncidentPhase.Self || IncidentFlags.Cleared(item.Alert.TimelineEntries)) return Task.FromResult(false);
                Note(item.Alert, IncidentTimelineEventType.Suggested, $"{item.Robot?.RobotCode} báo đã gỡ {what} ({error})", work,
                    payload: IncidentFlags.ClearedPayload, system: true);
                return Task.FromResult(true);
            }, cancellationToken);
    }

    /// <summary>closeInc(…, true) of engine.js for every open incident of this type of the robot, except one handed to a person.</summary>
    private async Task<IReadOnlyList<string>> CloseOpenAsync(Guid robotId, string type, Func<Case, Work, Task> close, CancellationToken ct)
    {
        var codes = await db.Alerts.AsNoTracking().Where(alert => alert.RobotId == robotId && alert.AlertType == type && alert.Status != AlertStatus.Resolved
            && alert.Phase != IncidentPhase.Human).Select(alert => alert.AlertCode).ToListAsync(ct);
        var closed = new List<string>();
        foreach (var code in codes)
            if (await ChangeAsync(code, async (item, work) =>
                {
                    // Handled as a broken robot: only the Operator closes it.
                    if (item.Alert.Status == AlertStatus.Resolved || item.Alert.Phase == IncidentPhase.Human || item.AsFault) return false;
                    await close(item, work);
                    return true;
                }, ct)) closed.Add(code);
        return closed;
    }

    private Task<string?> OpenAsync(string type, Guid? robotId, CancellationToken ct) => db.Alerts
        .Where(alert => alert.AlertType == type && alert.Status != AlertStatus.Resolved && (robotId == null || alert.RobotId == robotId))
        .Select(alert => alert.AlertCode).FirstOrDefaultAsync(ct);

    // ---------- Operator choices ----------

    /// <summary>incAccept of engine.js.</summary>
    private async Task<IncidentCommandError?> AcceptAsync(Case item, Work work, IncidentAction proposal, ApplyIncidentActionRequest request, CancellationToken ct)
    {
        var alert = item.Alert;
        if (IncidentRules.DecisionActions.Contains(proposal)) return await DecideAsync(item, work, proposal, request, ct);
        if (proposal == IncidentAction.Reassign)
        {
            var target = alert.ReplacementRobotId is { } id ? await db.Robots.SingleOrDefaultAsync(robot => robot.Id == id, ct) : null;
            var spare = await SpareAsync(item, ct);
            if (target is null || spare is null || !await ReadyAsync(target, item.Trip, ct))
            {
                await ProposeAsync(item, ct);
                Note(alert, IncidentTimelineEventType.Suggested, "Robot đề xuất vừa bận, policy đề xuất lại", work, action: alert.SuggestedAction);
                work.Toast("Robot đề xuất vừa bận, policy đề xuất lại");
                return null;
            }
        }
        if (proposal == IncidentAction.Human) return await HumanAsync(item, work, request.Assignee, ct);
        return await ResolveAsync(item, work, proposal, ct);
    }

    /// <summary>incOther of engine.js.</summary>
    private async Task<IncidentCommandError?> OtherAsync(Case item, Work work, IncidentAction action, ApplyIncidentActionRequest request, CancellationToken ct)
    {
        var alert = item.Alert;
        if (IncidentRules.DecisionActions.Contains(action)) return await DecideAsync(item, work, action, request, ct);
        if (action == IncidentAction.Human) return await HumanAsync(item, work, request.Assignee, ct);
        if (action == IncidentAction.Reassign)
        {
            if (item.Robot is null) return IncidentCommandError.NoSpareRobot;
            var wanted = (request.RobotId ?? request.TargetRobotId)?.Trim();
            Robot? spare;
            if (string.IsNullOrEmpty(wanted)) spare = await SpareAsync(item, ct);
            else
            {
                spare = await db.Robots.SingleOrDefaultAsync(robot => robot.RobotCode == wanted, ct);
                if (spare is null) return IncidentCommandError.RobotNotFound;
                if (spare.Id == item.Robot.Id || spare.RobotTypeId != item.Robot.RobotTypeId || spare.ZoneId != item.Robot.ZoneId || !await ReadyAsync(spare, item.Trip, ct)) spare = null;
            }
            if (spare is null) return IncidentCommandError.NoSpareRobot;
            (alert.SuggestedAction, alert.ReplacementRobotId) = (IncidentAction.Reassign, spare.Id);
        }
        else if (action == IncidentAction.Requeue) (alert.SuggestedAction, alert.ReplacementRobotId) = (IncidentAction.Requeue, null);
        return await ResolveAsync(item, work, action, ct);
    }

    /// <summary>incMis of engine.js: choices that decide on the incident itself.</summary>
    private async Task<IncidentCommandError?> DecideAsync(Case item, Work work, IncidentAction action, ApplyIncidentActionRequest request, CancellationToken ct)
    {
        var alert = item.Alert;
        var who = work.Who;
        switch (action)
        {
            case IncidentAction.AsFault:
                return await AsFaultAsync(item, work, request, ct);
            case IncidentAction.BrokerUp:
                Close(item, work, $"{who} xác nhận MQTT broker đã chạy lại, các robot kết nối lại", action);
                return null;
            case IncidentAction.WaitConn:
                Note(alert, IncidentTimelineEventType.ActionRequested, $"{who} chọn chờ robot kết nối lại", work, action: action);
                work.Toast("Robot kết nối lại thì sự cố tự đóng");
                return null;
        }

        var robot = item.Robot;
        if (alert.AlertType == "NOT_RECEIVED")
        {
            var stop = item.Trip?.TripStops.FirstOrDefault(value => value.Status == TripStopStatus.Arrived && value.Action == TripStopAction.Drop
                && (item.StopLocation is null || value.Location.Code == item.StopLocation));
            if (robot is null || stop is null) { Close(item, work, "Robot đã rời điểm giao", action); return null; }
            if (action == IncidentAction.WaitMore)
            {
                Command(robot, "EXTEND", work, new Dictionary<string, object> { ["seconds"] = IncidentRules.NotReceivedExtraSeconds });
                Close(item, work, $"{who} chọn chờ thêm 2 phút, robot đứng chờ tiếp", action);
                return null;
            }
            Close(item, work, $"{who} cho robot đi tiếp; ngăn còn hàng ghi DELIVERY_FAILED (người nhận vắng)", action);
            Command(robot, "CONFIRM", work);
            await FailAtStopAsync(item, work, ct);
            return null;
        }
        if (alert.AlertType == "PICKUP_SHORT")
        {
            var pickup = item.Trip is null ? null : PickupStop(item.Trip);
            if (robot is null || pickup is null || pickup.Status == TripStopStatus.Done) { Close(item, work, "Robot đã rời điểm lấy", action); return null; }
            if (action == IncidentAction.WaitMore)
            {
                Command(robot, "EXTEND", work, new Dictionary<string, object> { ["seconds"] = IncidentRules.PickupExtraSeconds });
                Close(item, work, $"{who} chọn chờ thêm, kho xếp nốt hàng", action);
                return null;
            }
            var codes = string.Join(", ", item.Remaining.Select(mission => mission.MissionCode));
            Close(item, work, $"{who} cho robot đi với phần đã có; {codes} về hàng chờ (RESCHEDULED)", action);
            GoPartial(item, work, pickup);
            Command(robot, "CONFIRM", work);
            return null;
        }
        return IncidentCommandError.ActionNotAllowed;
    }

    /// <summary>resolve(HUMAN): the incident waits for the Operator to confirm the delivery by hand.
    /// Only an Operator of the incident's floor can be sent: an Operator of another floor cannot open the incident.</summary>
    private async Task<IncidentCommandError?> HumanAsync(Case item, Work work, string? assignee, CancellationToken ct)
    {
        var name = assignee?.Trim();
        if (string.IsNullOrEmpty(name)) return IncidentCommandError.AssigneeRequired;
        var alert = item.Alert;
        var found = await db.Users.AsNoTracking()
            .Where(value => value.FullName == name && value.IsActive && value.DeletedAt == null && value.Role.Name == "OPERATOR").OrderBy(value => value.CreatedAt)
            .Select(value => new { value.Id, value.FullName, value.ZoneId }).ToListAsync(ct);
        if (found.Count == 0) return IncidentCommandError.AssigneeRequired;
        var user = found.FirstOrDefault(value => alert.ZoneId is null || value.ZoneId == alert.ZoneId);
        if (user is null) return IncidentCommandError.AssigneeOtherFloor;
        // Emptied by the department since the incident was raised: somebody still has to look after the robot.
        var mode = alert.CargoState is IncidentCargoState.Onboard or IncidentCargoState.Pickup && item.Remaining.Count == 0 ? "none" : HumanMode(alert);
        (alert.AssignedToUserId, alert.AssignedToName, alert.AssignedAt) = (user.Id, user.FullName, work.Now);
        foreach (var mission in item.Remaining.Where(value => value.Status == MissionStatus.Assigned)) Move(mission, MissionStatus.InProgress, work, $"{alert.AlertCode}: {user.FullName} giao tay");
        var doing = mode switch
        {
            "deliver" => "tới chỗ robot, lấy hàng trong robot và giao các điểm còn lại bằng tay",
            "pickup" => "tới điểm lấy hàng, lấy hàng và giao tay",
            "fix" => "gọi khoa xác nhận rồi mang hàng bị lấy nhầm giao bù cho đúng khoa",
            "none" => "tới kiểm tra robot, không còn hàng phải giao tay",
            _ => "tới làm nốt các điểm còn lại của chuyến định kỳ"
        };
        Note(alert, IncidentTimelineEventType.ActionRequested, $"{work.Who} cử {user.FullName} {doing}", work, action: IncidentAction.Human, fromPhase: IncidentPhase.Decide, toPhase: IncidentPhase.Human,
            payload: JsonSerializer.Serialize(new { assignee = user.FullName }));
        alert.Phase = IncidentPhase.Human;
        // It stopped on its own at an obstacle: it must not drive off when the way is clear while somebody walks up to it.
        if (item.Robot is { } robot && IncidentRules.SelfTypes.Contains(alert.AlertType)) Halt(robot, work);
        Audit(work, alert, "INCIDENT_HUMAN_SENT", text: $"{alert.AlertCode}{(item.Robot is { } at ? $" · {at.RobotCode}" : string.Empty)}: cử {user.FullName} {doing}");
        work.Toast($"Đã cử {user.FullName} tới xử lý {alert.AlertCode}");
        return null;
    }

    /// <summary>resolve(HUMAN_DONE): missions COMPLETED_BY_HUMAN; after a robot fault the robot goes to maintenance or charging.</summary>
    private async Task<IncidentCommandError?> HumanDoneAsync(Case item, Work work, IncidentAction after, CancellationToken ct)
    {
        var alert = item.Alert;
        var name = alert.AssignedToName ?? string.Empty;
        if (alert.AlertType == "WRONG_SLOT")
        {
            foreach (var mission in item.Remaining) CompleteByHuman(mission, work, ByHand(alert));
            var resolution = $"{name} đã giao bù {string.Join(", ", item.Remaining.Select(mission => mission.MissionCode))} cho đúng khoa (COMPLETED_BY_HUMAN)";
            Note(alert, IncidentTimelineEventType.ActionRequested, $"{work.Who} xác nhận đã giao bù xong", work, action: IncidentAction.HumanDone, fromPhase: IncidentPhase.Human, toPhase: IncidentPhase.Done);
            Done(item, work, resolution, system: false);
            Audit(work, alert, "INCIDENT_RESOLVED");
            work.Toast($"Đã xử lý {alert.AlertCode}");
            return null;
        }
        var robot = item.Robot;
        var count = item.Remaining.Count > 0 ? item.Remaining.Count : item.Left.Count;
        foreach (var mission in item.Remaining) CompleteByHuman(mission, work, ByHand(alert));
        if (item.Trip is { } trip)
        {
            foreach (var stop in trip.TripStops.Where(value => value.Status is not (TripStopStatus.Done or TripStopStatus.Skipped))) { stop.Status = TripStopStatus.Done; stop.DepartedAt ??= work.Now; }
            foreach (var mission in trip.Missions.Where(value => value.OnboardSince is not null)) { mission.OnboardSince = null; mission.ReturnedAt = work.Now; }
        }
        var charge = after == IncidentAction.Charge;
        var route = alert.CargoState == IncidentCargoState.Route;
        var done = count == 0 ? $"{name} đã kiểm tra {robot?.RobotCode}, không còn hàng phải giao tay"
            : $"{name} đã {(route ? "làm nốt chuyến định kỳ" : $"giao tay {count} điểm")} (COMPLETED_BY_HUMAN), thu hồi hàng còn sót trong {robot?.RobotCode}";
        var text = $"{done}; {robot?.RobotCode} {(charge ? "về sạc" : "chuyển sang bảo trì")}";
        var confirmed = count == 0 ? "đã kiểm tra, không còn hàng phải giao" : route ? "đã làm nốt các điểm còn lại" : "đã giao tay xong";
        Note(alert, IncidentTimelineEventType.ActionRequested, $"{work.Who} xác nhận {confirmed}; robot {(charge ? "về sạc" : "chuyển sang bảo trì")}", work, action: IncidentAction.HumanDone,
            fromPhase: IncidentPhase.Human, toPhase: IncidentPhase.Done, payload: JsonSerializer.Serialize(new { after = DatabaseNames.Of(after) }));
        CutTrip(item, work);
        await AfterAsync(item, work, charge, ct);
        Finish(item, work, text, system: false);
        return null;
    }

    /// <summary>asFault() of engine.js: B4, B5, B6 handled like a broken robot (B1 or B2).</summary>
    private async Task<IncidentCommandError?> AsFaultAsync(Case item, Work work, ApplyIncidentActionRequest request, CancellationToken ct)
    {
        var alert = item.Alert;
        var robot = item.Robot;
        if (robot is not null) item.Trip = await ActiveTripAsync(robot.Id, ct);
        TakeCargo(item);
        LinkMissions(alert, item.Remaining, work.Now);
        if (robot is not null && TripCargo.Of(item.Trip).MustBeAsked(robot, item.Unsure) && Answer(item, robot, work, request) is { } error) return error;
        (item.AsFault, item.Unsure) = (true, false);
        if (robot is not null) Halt(robot, work);
        alert.TripId = item.Trip?.Id ?? alert.TripId;
        var cargo = alert.CargoState switch { IncidentCargoState.Onboard => "B2: hàng đã lên robot", IncidentCargoState.Pickup => "B1: hàng còn ở điểm lấy", _ => "không chở hàng" };
        Note(alert, IncidentTimelineEventType.ActionRequested, $"{work.Who} chọn xử lý như robot hỏng ({cargo})", work, action: IncidentAction.AsFault);
        await SuggestAsync(item, work, ct);
        await PostProposeAsync(item, work, ct);
        return null;
    }

    /// <summary>
    /// The Operator looked into the robot and says what it could not report: whether it has loaded, and which departments already have their cargo.
    /// A delivery on the word of a person is COMPLETED_BY_HUMAN: COMPLETED needs the sensor (BR-17).
    /// </summary>
    private IncidentCommandError? Answer(Case item, Robot robot, Work work, ApplyIncidentActionRequest request)
    {
        var alert = item.Alert;
        var received = (request.Received ?? []).Select(code => code.Trim()).ToHashSet(StringComparer.Ordinal);
        if (!DatabaseNames.TryParse(request.Cargo, out IncidentCargoState cargo) || cargo is not (IncidentCargoState.Pickup or IncidentCargoState.Onboard)) return IncidentCommandError.CargoRequired;
        if (cargo == IncidentCargoState.Pickup)
        {
            if (alert.CargoState != IncidentCargoState.Pickup || received.Count > 0) return IncidentCommandError.InvalidRequest;
            Note(alert, IncidentTimelineEventType.ActionRequested, $"{work.Who} đã xem {robot.RobotCode}: chưa lấy hàng", work, action: IncidentAction.AsFault);
            return null;
        }
        if (received.Any(code => item.Remaining.All(mission => mission.MissionCode != code))) return IncidentCommandError.InvalidRequest;

        var trip = item.Trip!;
        if (PickupStop(trip) is { } pickup && TripCargo.IsOpen(pickup)) Pass(pickup, work);
        if (trip.Status == TripStatus.Dispatched) (trip.Status, trip.StartedAt) = (TripStatus.InProgress, trip.StartedAt ?? work.Now);
        foreach (var mission in item.Remaining.Where(value => value.Status == MissionStatus.Assigned))
        {
            (mission.PickedUpAt, mission.OnboardSince) = (mission.PickedUpAt ?? work.Now, work.Now);
            Move(mission, MissionStatus.InProgress, work, $"{alert.AlertCode}: {work.Who} xác nhận {robot.RobotCode} đã lấy hàng");
        }
        foreach (var mission in item.Remaining.Where(value => received.Contains(value.MissionCode)))
            CompleteByHuman(mission, work, $"{alert.AlertCode}: {work.Who} xác nhận khoa đã nhận hàng");
        foreach (var stop in trip.TripStops.Where(value => value.Action == TripStopAction.Drop && TripCargo.IsOpen(value)
            && !trip.Missions.Any(mission => mission.ToLocationId == value.LocationId && TripCargo.IsOpen(mission)))) Pass(stop, work);
        work.Trips.Add(trip.Id);
        TakeCargo(item);
        var left = string.Join(", ", item.Remaining.Select(mission => mission.MissionCode));
        Note(alert, IncidentTimelineEventType.ActionRequested, received.Count == 0 ? $"{work.Who} đã xem {robot.RobotCode}: hàng đang trong robot"
            : $"{work.Who} đã xem {robot.RobotCode}: khoa đã nhận {string.Join(", ", received.Order(StringComparer.Ordinal))}{(left.Length == 0 ? ", robot hết hàng" : $", còn trong robot {left}")}",
            work, action: IncidentAction.AsFault);
        return null;
    }

    private static void Pass(TripStop stop, Work work) => (stop.Status, stop.ArrivedAt, stop.DepartedAt) = (TripStopStatus.Done, stop.ArrivedAt ?? work.Now, stop.DepartedAt ?? work.Now);

    /// <summary>The proposal of the policy after the situation changed, with its line on the timeline.</summary>
    private async Task SuggestAsync(Case item, Work work, CancellationToken ct)
    {
        var alert = item.Alert;
        var target = await ProposeAsync(item, ct);
        Note(alert, IncidentTimelineEventType.Suggested, $"Đề xuất: {IncidentRules.ActionLabel(alert.AlertType, alert.SuggestedAction!.Value)}{(target is null ? string.Empty : " → " + target.RobotCode)}",
            work, action: alert.SuggestedAction);
    }

    // ---------- resolve() of engine.js ----------

    private async Task<IncidentCommandError?> ResolveAsync(Case item, Work work, IncidentAction action, CancellationToken ct, bool system = false, string? reason = null)
    {
        var alert = item.Alert;
        var robot = item.Robot;
        var who = system ? SystemName : work.Who;
        var code = robot?.RobotCode;
        string resolution;
        switch (action)
        {
            case IncidentAction.Resume:
                if (robot is not null)
                {
                    // The command would never arrive: the incident stays open instead of leaving a robot that stands still with nobody watching.
                    if (!robot.IsConnected) return IncidentCommandError.RobotOffline;
                    Command(robot, "RESUME", work, system ? null : RobotCommands.ByOperator);
                    robot.State = item.Trip is null ? RobotState.Available : RobotState.OnTrip;
                    work.Robots.Add(robot.RobotCode);
                }
                resolution = $"Operator xác nhận đã gỡ {IncidentRules.TypeName(alert.AlertType).ToLowerInvariant()}, {code} tiếp tục chuyến";
                Note(alert, Event(system), "Operator xác nhận đã xử lý tại chỗ, robot tiếp tục chuyến", work, action: action, system: system);
                break;
            case IncidentAction.Reassign:
                var target = alert.ReplacementRobotId is { } id ? await db.LockRobotAsync(id, ct) : null;
                if (target is null || robot is null) return IncidentCommandError.NoSpareRobot;
                resolution = await ReassignAsync(item, work, target, ct);
                CutTrip(item, work);
                Maintain(robot, work);
                Note(alert, Event(system), $"{who} giao lại cho {target.RobotCode}", work, action: action, system: system);
                break;
            case IncidentAction.Requeue:
                foreach (var mission in item.Remaining) Requeue(mission, work, alert, raisePriority: true);
                resolution = $"{item.Remaining.Count} điểm về hàng đợi với ưu tiên cao (RESCHEDULED), chờ robot cùng loại rảnh";
                CutTrip(item, work);
                if (robot is not null) Maintain(robot, work);
                Note(alert, Event(system), $"{who} đưa về hàng đợi", work, action: action, system: system);
                work.Requeued = true;
                break;
            case IncidentAction.Fail:
                foreach (var mission in item.Remaining.Where(value => value.Status is MissionStatus.Assigned or MissionStatus.InProgress))
                {
                    var from = mission.Status;
                    (mission.Status, mission.FailReason, mission.FailNote, mission.CompletedAt) = (MissionStatus.DeliveryFailed, MissionFailReason.Other, reason, work.Now);
                    mission.FailCount++; mission.Version++;
                    History(mission, from, work, $"{alert.AlertCode}: {reason}");
                }
                resolution = $"Đánh dấu thất bại: {reason}";
                CutTrip(item, work);
                if (robot is not null) Maintain(robot, work);
                Note(alert, Event(system), $"{who} đánh dấu thất bại: {reason}", work, action: action, system: system);
                break;
            case IncidentAction.Charge:
                CutTrip(item, work);
                await AfterAsync(item, work, charge: true, ct);
                resolution = "Gửi robot về trạm sạc";
                Note(alert, Event(system), $"{who} gửi robot về sạc", work, action: action, system: system);
                break;
            case IncidentAction.Maintenance:
                CutTrip(item, work);
                if (robot is not null) Maintain(robot, work);
                resolution = "Gửi robot đi bảo trì";
                Note(alert, Event(system), $"{who} gửi robot đi bảo trì", work, action: action, system: system);
                break;
            case IncidentAction.Notify:
                resolution = "Operator đã ghi nhận";
                Note(alert, Event(system), $"{who} ghi nhận", work, action: action, system: system);
                break;
            default:
                return IncidentCommandError.ActionNotAllowed;
        }
        Finish(item, work, resolution, system);
        return null;
    }

    /// <summary>The end of resolve(): closed, logged and announced.</summary>
    private void Finish(Case item, Work work, string resolution, bool system)
    {
        var alert = item.Alert;
        Done(item, work, resolution, system);
        Audit(work, alert, "INCIDENT_RESOLVED", system);
        work.Toast(system ? $"{alert.AlertCode}: {resolution}" : $"Đã xử lý {alert.AlertCode}");
    }

    /// <summary>closeInc() of engine.js.</summary>
    private void Close(Case item, Work work, string text, IncidentAction? action, string? timeline = null)
    {
        var system = work.ActorId is null;
        Note(item.Alert, Event(system), timeline ?? text, work, action: action, toPhase: IncidentPhase.Done, system: system);
        Done(item, work, text, system);
        Audit(work, item.Alert, "INCIDENT_CLOSED", system);
    }

    private static void Done(Case item, Work work, string resolution, bool system)
    {
        var alert = item.Alert;
        (alert.Status, alert.Phase, alert.ResolvedAt, alert.ResolutionNote) = (AlertStatus.Resolved, IncidentPhase.Done, work.Now, resolution);
        alert.ResolvedByUserId = system ? null : work.ActorId;
        if (system) alert.AutoResolvedAt = work.Now;
    }

    /// <summary>postPropose(): B1 with a free robot of the same type is handed over by the system without the Operator.</summary>
    private async Task PostProposeAsync(Case item, Work work, CancellationToken ct)
    {
        var alert = item.Alert;
        if (alert.Status == AlertStatus.Resolved || alert.SuggestedAction != IncidentAction.Reassign || alert.CargoState != IncidentCargoState.Pickup) return;
        Note(alert, IncidentTimelineEventType.Suggested, "B1: còn robot cùng loại rảnh, hệ thống tự giao cả chuyến cho robot đó, chạy lại từ điểm lấy", work);
        await ResolveAsync(item, work, IncidentAction.Reassign, ct, system: true);
    }

    /// <summary>propose() of engine.js. Returns the replacement robot when REASSIGN is proposed.</summary>
    private async Task<Robot?> ProposeAsync(Case item, CancellationToken ct, bool ignoreSpare = false)
    {
        var alert = item.Alert;
        var spare = ignoreSpare ? null : await SpareAsync(item, ct);
        var action = IncidentRules.Propose(alert.AlertType, Cargo(alert), item.AsFault, item.Robot is not null, spare is not null, item.Unsure);
        alert.SuggestedAction = action;
        alert.ReplacementRobotId = action == IncidentAction.Reassign ? spare!.Id : null;
        return action == IncidentAction.Reassign ? spare : null;
    }

    /// <summary>selfTick() of engine.js. False when the next try is not due yet.</summary>
    private async Task<bool> SelfTryAsync(Case item, Work work, CancellationToken ct)
    {
        var alert = item.Alert;
        var tries = IncidentFlags.SelfTries(alert.TimelineEntries);
        if (work.Now < alert.CreatedAt.AddSeconds(IncidentRules.SelfSeconds * (tries + 1))) return false;
        tries++;
        var steps = IncidentRules.SelfSteps[alert.AlertType];
        var step = steps[Math.Min(tries - 1, steps.Length - 1)];
        var robot = item.Robot;
        // A robot that reported the way clear (Webots OBSTACLE) succeeds at the next try; a scenario decides it beforehand.
        if (IncidentFlags.Cleared(alert.TimelineEntries) || IncidentFlags.Detected(alert.TimelineEntries).SelfFixSucceeds == true && tries >= 2)
        {
            var resolution = $"{robot?.RobotCode} tự xử lý thành công sau {tries} lần ({step.ToLowerInvariant()}), tiếp tục chuyến";
            Note(alert, IncidentTimelineEventType.AutoResolved, $"Lần {tries}/{IncidentRules.SelfMax}: {step} → thành công, tiếp tục chuyến", work, fromPhase: IncidentPhase.Self, toPhase: IncidentPhase.Done, system: true);
            Done(item, work, resolution, system: true);
            Audit(work, alert, "INCIDENT_SELF_FIXED", system: true);
            if (robot is not null)
            {
                Command(robot, "RESUME", work);
                if (robot.State == RobotState.Error) robot.State = item.Trip is null ? RobotState.Available : RobotState.OnTrip;
            }
            return true;
        }
        Note(alert, IncidentTimelineEventType.PhaseChanged, $"Lần {tries}/{IncidentRules.SelfMax}: {step} → chưa được", work, fromPhase: IncidentPhase.Self, toPhase: IncidentPhase.Self, system: true);
        if (tries < IncidentRules.SelfMax) return true;

        if (robot is not null)
        {
            robot.State = RobotState.Error;
            work.Robots.Add(robot.RobotCode);
            item.Trip = await ActiveTripAsync(robot.Id, ct);
        }
        TakeCargo(item);
        LinkMissions(alert, item.Remaining, work.Now);
        (alert.Phase, alert.Severity) = (IncidentPhase.Decide, IncidentRules.Severity(alert.AlertType, selfFailed: true));
        Note(alert, IncidentTimelineEventType.PhaseChanged, "Robot không tự xử lý được: dừng nhiệm vụ, robot ở trạng thái ERROR, đứng yên tại chỗ, chờ Operator", work,
            fromPhase: IncidentPhase.Self, toPhase: IncidentPhase.Decide, system: true);
        var target = await ProposeAsync(item, ct);
        Note(alert, IncidentTimelineEventType.Suggested, $"Policy đề xuất: {IncidentRules.ActionLabel(alert.AlertType, alert.SuggestedAction!.Value)}{(target is null ? string.Empty : " → " + target.RobotCode)}",
            work, action: alert.SuggestedAction);
        Audit(work, alert, "INCIDENT_RAISED", system: true);
        await PostProposeAsync(item, work, ct);
        return true;
    }

    // ---------- Effects on missions, trips and robots ----------

    /// <summary>REASSIGN of resolve(): the replacement robot gets a new trip from the pickup (or the stops left of a route) and its order.</summary>
    private async Task<string> ReassignAsync(Case item, Work work, Robot target, CancellationToken ct)
    {
        var old = item.Trip;
        var now = work.Now;
        var zone = await db.Zones.AsNoTracking().SingleAsync(value => value.Id == target.ZoneId, ct);
        var map = await db.MapVersions.AsNoTracking().Where(value => value.ZoneId == target.ZoneId && value.Status == MapVersionStatus.Published).Select(value => (Guid?)value.Id).FirstOrDefaultAsync(ct);
        var trip = new Trip
        {
            Id = Guid.NewGuid(), TripCode = await db.NextTripCodeAsync(ct), ZoneId = target.ZoneId, RobotId = target.Id, MapVersionId = map ?? old!.MapVersionId,
            PlanId = old?.PlanId, ReplacesTripId = old?.Id, Kind = old?.Kind is TripKind.Waste or TripKind.Clean ? old.Kind : TripKind.Reassign,
            DispatchedByUserId = work.ActorId, CreatedAt = now, DispatchedAt = now, Status = TripStatus.Dispatched
        };
        db.Trips.Add(trip);
        var stops = new List<(TripStop Stop, Location Location, List<Mission> Missions)>();
        string text;
        if (item.Alert.CargoState == IncidentCargoState.Route)
        {
            foreach (var stop in item.Left) stops.Add((new TripStop { Id = Guid.NewGuid(), TripId = trip.Id, Seq = stops.Count + 1, LocationId = stop.LocationId, Action = TripStopAction.RoutePoint, Status = TripStopStatus.Pending }, stop.Location, []));
            foreach (var mission in item.Remaining) { mission.TripId = trip.Id; mission.Version++; }
            text = $"{target.RobotCode} làm nốt {item.Left.Count} điểm còn lại; {item.Robot!.RobotCode} chuyển sang bảo trì";
        }
        else
        {
            var source = item.Remaining[0].FromLocationId;
            var pickup = item.Pickup ?? await db.Locations.SingleAsync(value => value.Id == source, ct);
            var ordered = await OrderAsync(zone, target, pickup, item.Remaining, ct);
            stops.Add((new TripStop { Id = Guid.NewGuid(), TripId = trip.Id, Seq = 1, LocationId = pickup.Id, Action = TripStopAction.Pickup, Status = TripStopStatus.Pending }, pickup, ordered));
            foreach (var group in ordered.GroupBy(mission => mission.ToLocationId))
            {
                var location = group.First().ToLocation!;
                stops.Add((new TripStop { Id = Guid.NewGuid(), TripId = trip.Id, Seq = stops.Count + 1, LocationId = location.Id, Action = TripStopAction.Drop, Status = TripStopStatus.Pending }, location, group.ToList()));
            }
            var slot = 0;
            foreach (var mission in ordered)
            {
                var from = mission.Status;
                (mission.TripId, mission.SlotNo, mission.Status, mission.OnboardSince, mission.PickedUpAt) = (trip.Id, ++slot, MissionStatus.Assigned, null, null);
                mission.Version++;
                History(mission, from, work, $"{item.Alert.AlertCode}: giao lại cho {target.RobotCode}");
                work.Missions.Add(mission.Id);
            }
            text = $"Giao lại cả chuyến ({ordered.Count} điểm) cho {target.RobotCode}, robot thay thế lấy lại hàng ở {pickup.Name}; {item.Robot!.RobotCode} chuyển sang bảo trì";
        }
        foreach (var (stop, _, _) in stops) db.TripStops.Add(stop);
        target.State = RobotState.OnTrip;
        var home = await db.ChargingStations.AsNoTracking().Where(value => value.Id == target.HomeChargingStationId).Select(value => value.Location.MapNodeCode).SingleOrDefaultAsync(ct);
        var stopNodes = stops.Select(value => (value.Stop.Seq, value.Location.MapNodeCode)).ToList();
        // Without a way (a locked edge) the order goes without path and the robot finds its own way.
        var leg = stopNodes.Count == 0 ? null : RobotPaths.Build(await MapRoutes.LoadAsync(db, trip.MapVersionId, ct), home ?? stopNodes[0].MapNodeCode, stopNodes, home);
        var orderStops = await RobotOrderStops.LoadAsync(db, ct);
        var commandId = Guid.NewGuid();
        var order = new
        {
            orderId = trip.TripCode, commandId, robotId = target.RobotCode, mapVersionId = trip.MapVersionId, issuedAt = new DateTimeOffset(now, TimeSpan.Zero),
            stops = stops.Select(value => orderStops.Stop(value.Stop.Seq, value.Location.MapNodeCode, value.Stop.Action, value.Missions)).ToList(),
            path = leg?.Path, returnPath = leg?.ReturnPath,
            compartments = stops.Where(value => value.Stop.Action == TripStopAction.Pickup).SelectMany(value => value.Missions)
                .Select(mission => new { slot = mission.SlotNo, taskId = mission.MissionCode, item = mission.ItemCodeSnapshot, qty = mission.Quantity, expectedKg = mission.WeightKgSnapshot }).ToList()
        };
        db.RobotCommandOutbox.Add(new RobotCommandOutbox
        {
            Id = commandId, CommandType = "DISPATCH_TRIP", RobotId = target.Id, TripId = trip.Id, PlanId = trip.PlanId, Topic = $"rmms/v1/{target.RobotCode}/order",
            PayloadJson = JsonSerializer.Serialize(order), Status = RobotCommandOutboxStatus.Pending, AttemptCount = 0, NextAttemptAt = now, CreatedAt = now, UpdatedAt = now
        });
        var first = stops.FirstOrDefault();
        work.Feed.Add(new ActivityLog
        {
            UserId = work.ActorId, Timestamp = now, Action = "TRIP_DISPATCHED", TargetObject = $"Trip:{trip.Id:D}", ZoneId = trip.ZoneId, EventKind = "ok",
            DisplayText = item.Alert.CargoState == IncidentCargoState.Route
                ? $"{target.RobotCode} nhận chuyến {trip.TripCode}: làm nốt {stops.Count} điểm của {item.Robot!.RobotCode}"
                : $"{target.RobotCode} nhận chuyến {trip.TripCode}: lấy hàng ở {first.Location?.Name}, {item.Remaining.Count} ngăn, giao {stops.Count - 1} khoa"
        });
        work.Trips.Add(trip.Id);
        work.Robots.Add(target.RobotCode);
        return text;
    }

    /// <summary>bestSeq() of engine.js: the order of the stops that delivers best, from the dispatch planner.</summary>
    private async Task<List<Mission>> OrderAsync(Zone zone, Robot target, Location pickup, IReadOnlyList<Mission> missions, CancellationToken ct)
    {
        var context = await PlanningContext.LoadAsync(db, zone, clock.GetUtcNow().UtcDateTime, ct);
        if (context is null || context.Robots.All(robot => robot.Id != target.Id) || missions.Any(mission => mission.ToLocation is null)) return missions.ToList();
        var list = missions.Select(mission => new PlannerMission(mission.Id, mission.MissionCode, target.RobotTypeId, pickup.MapNodeCode, mission.ToLocation!.MapNodeCode,
            mission.Priority, mission.DeadlineAt, mission.CreatedAt, 0)).ToList();
        var planner = new DispatchPlanner(context.Settings, context.Robots, list, context.Routes.Distance);
        var best = planner.Evaluate(new Dictionary<Guid, List<PlannerMission>> { [target.Id] = list }, fixedOrder: false).Trips.Single().Missions;
        return best.Select(planned => missions.Single(mission => mission.Id == planned.Id)).ToList();
    }

    /// <summary>closeStop() of engine.js through the trip service: the compartments still loaded at this department fail (recipient absent).</summary>
    private async Task FailAtStopAsync(Case item, Work work, CancellationToken ct)
    {
        if (item.Trip is not { } trip || tripExecution is null) return;
        foreach (var mission in item.Remaining.Where(value => value.Status == MissionStatus.InProgress))
        {
            await tripExecution.ApplyAsync(new TripExecutionEvent(trip.Id, trip.RobotId, TripExecutionEventType.DeliveryFailed, new DateTimeOffset(work.Now, TimeSpan.Zero), MissionId: mission.Id), ct);
            work.Missions.Add(mission.Id);
        }
        work.Trips.Add(trip.Id);
    }

    /// <summary>goPartial() of engine.js: the missions the store did not load go back to the queue, departments left without a mission are skipped.</summary>
    private void GoPartial(Case item, Work work, TripStop pickup)
    {
        var trip = item.Trip!;
        foreach (var mission in item.Remaining) Requeue(mission, work, item.Alert, raisePriority: false);
        var kept = trip.Missions.Where(mission => mission.TripId == trip.Id).Select(mission => mission.ToLocationId).ToHashSet();
        var skipped = trip.TripStops.Where(value => value.Seq > pickup.Seq && value.Action == TripStopAction.Drop && !kept.Contains(value.LocationId)).ToList();
        foreach (var stop in skipped) stop.Status = TripStopStatus.Skipped;
        // The robot would still drive to these departments (it routes through every stop of the order).
        if (skipped.Count > 0 && item.Robot is { IsConnected: true } robot)
            Command(robot, "SKIP", work, new Dictionary<string, object> { ["orderId"] = trip.TripCode, ["stopSeqs"] = skipped.Select(stop => stop.Seq).OrderBy(seq => seq).ToList() });
        work.Trips.Add(trip.Id);
        work.Feed.Add(new ActivityLog
        {
            Timestamp = work.Now, Action = "TRIP_LEFT_PARTIAL", TargetObject = $"Trip:{trip.Id:D}", ZoneId = trip.ZoneId, EventKind = "warn",
            DisplayText = $"{item.Robot!.RobotCode} rời {pickup.Location.Name} với phần hàng đã có; {string.Join(", ", item.Remaining.Select(mission => mission.MissionCode))} về hàng chờ (RESCHEDULED)"
        });
    }

    private void Requeue(Mission mission, Work work, Alert alert, bool raisePriority)
    {
        var from = mission.Status;
        (mission.Status, mission.TripId, mission.Trip, mission.SlotNo) = (MissionStatus.Rescheduled, null, null, null);
        (mission.PickedUpAt, mission.StartedAt, mission.OnboardSince, mission.FailReason, mission.FailNote) = (null, null, null, null, null);
        if (raisePriority && mission.Priority == MissionPriority.Normal) mission.Priority = MissionPriority.High;
        mission.Version++;
        History(mission, from, work, $"{alert.AlertCode}: về hàng chờ");
        work.Missions.Add(mission.Id);
    }

    /// <summary>The cargo of these waiting missions is still on the robot: they leave the queue and are delivered from it by hand (B2).</summary>
    private void TakeBack(Case item, Guid tripId, IReadOnlyDictionary<Guid, int>? slots, Work work)
    {
        item.Alert.TripId = tripId;
        foreach (var mission in item.Remaining)
        {
            (mission.TripId, mission.PickedUpAt, mission.OnboardSince) = (tripId, work.Now, work.Now);
            mission.SlotNo = slots is not null && slots.TryGetValue(mission.Id, out var slot) ? slot : null;
            Move(mission, MissionStatus.InProgress, work, $"Hàng còn trong {item.Robot?.RobotCode}, giao tay từ robot");
            work.LeftQueue.Add(mission.Id);
        }
    }

    private static string ByHand(Alert alert) => $"{alert.AlertCode}: {alert.AssignedToName} giao tay";

    private void CompleteByHuman(Mission mission, Work work, string reason)
    {
        if (mission.Status is MissionStatus.Completed or MissionStatus.CompletedByHuman or MissionStatus.Cancelled) return;
        var from = mission.Status;
        (mission.Status, mission.CompletedAt, mission.OnboardSince, mission.FailReason, mission.FailNote) = (MissionStatus.CompletedByHuman, work.Now, null, null, null);
        mission.Version++;
        History(mission, from, work, reason);
        work.Missions.Add(mission.Id);
    }

    private void Move(Mission mission, MissionStatus to, Work work, string reason)
    {
        var from = mission.Status;
        mission.Status = to; mission.StartedAt ??= work.Now; mission.Version++;
        History(mission, from, work, reason);
        work.Missions.Add(mission.Id);
    }

    private void History(Mission mission, MissionStatus from, Work work, string reason) => db.MissionStatusHistories.Add(new MissionStatusHistory
    {
        Id = Guid.NewGuid(), MissionId = mission.Id, FromStatus = from, ToStatus = mission.Status, ChangedByUserId = work.ActorId, ChangedAt = work.Now, Reason = reason
    });

    /// <summary>
    /// cutTrip of resolve(): the old trip ends; it was handed over unless nothing was left to deliver. CANCEL also ends a STOP of a robot
    /// without a trip (robot rảnh báo lỗi).
    /// </summary>
    private static void CutTrip(Case item, Work work)
    {
        if (item.Robot is { } robot) Command(robot, "CANCEL", work);
        // The robot is left to a person who empties it: cargo of a failed delivery can be delivered again or cancelled.
        foreach (var mission in item.Remaining.Concat(item.Trip?.Missions ?? []).Where(value => value is { Status: MissionStatus.DeliveryFailed, OnboardSince: not null }))
            (mission.OnboardSince, mission.ReturnedAt) = (null, work.Now);
        if (item.Trip is not { Status: TripStatus.Dispatched or TripStatus.InProgress } trip) return;
        trip.Status = item.Alert.CargoState == IncidentCargoState.None ? TripStatus.Completed : TripStatus.Aborted;
        trip.CompletedAt ??= work.Now;
        work.Trips.Add(trip.Id);
    }

    /// <summary>robotAfter() of engine.js.</summary>
    private async Task AfterAsync(Case item, Work work, bool charge, CancellationToken ct)
    {
        if (item.Robot is not { } robot) return;
        if (!charge) { Maintain(robot, work); return; }
        robot.State = RobotState.Available;
        work.Robots.Add(robot.RobotCode);
        // The session waits for the robot to report CHARGING at its station. CHARGE goes after the CANCEL of CutTrip (outbox order).
        if (charging is not null) await charging.QueueToHomeStationAsync(robot.Id, work.ActorId, work.Now, ct);
        if (robot.IsConnected) Command(robot, "CHARGE", work);
    }

    private static void Maintain(Robot robot, Work work)
    {
        robot.State = RobotState.Maintenance;
        work.Robots.Add(robot.RobotCode);
    }

    /// <summary>The robot stands still: STOP to the robot, ERROR in the database unless it only pauses to clear the way itself.</summary>
    private static void Halt(Robot robot, Work work, bool error = true)
    {
        if (error) robot.State = RobotState.Error;
        Command(robot, "STOP", work);
        work.Robots.Add(robot.RobotCode);
    }

    // The outbox sends in NextAttemptAt order: STOP before CANCEL of the same robot.
    private static void Command(Robot robot, string command, Work work, IReadOnlyDictionary<string, object>? fields = null) =>
        work.Commands.Add(RobotCommands.Create(robot, command, work.Now.AddMicroseconds(work.Sequence++), fields));

    // ---------- Reading the incident ----------

    private async Task<Case?> LoadAsync(string code, CancellationToken ct)
    {
        var alert = await db.Alerts.FromSqlInterpolated($"SELECT * FROM public.\"Alerts\" WHERE \"AlertCode\" = {code} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (alert is null) return null;
        await db.Entry(alert).Reference(value => value.Zone).LoadAsync(ct);
        await db.Entry(alert).Collection(value => value.TimelineEntries).LoadAsync(ct);
        await db.Entry(alert).Collection(value => value.AlertMissions).LoadAsync(ct);
        var robot = alert.RobotId is { } robotId ? await db.LockRobotAsync(robotId, ct) : null;
        var trip = alert.TripId is { } tripId ? await TripAsync(tripId, ct) : null;
        if (trip is not null && trip.Status is not (TripStatus.Dispatched or TripStatus.InProgress)) trip = null;
        var missions = await MissionsAsync(alert.AlertMissions.Select(link => link.MissionId).ToList(), ct);
        var item = new Case(alert)
        {
            Robot = robot, Trip = trip, AsFault = IncidentFlags.AsFault(alert.TimelineEntries), Unsure = IncidentFlags.CargoUnsure(alert.TimelineEntries),
            StopLocation = IncidentFlags.Detected(alert.TimelineEntries).StopLocation, Linked = missions,
            // Of a robot only what its trip still has to deliver: by now the robot may have delivered some, or another robot has them.
            Remaining = alert.Category == AlertCategory.Robot ? missions.Where(mission => mission.TripId == alert.TripId && TripCargo.IsOpen(mission)).ToList() : missions
        };
        item.Pickup = trip is null ? null : PickupStop(trip)?.Location;
        if (trip is not null && alert.CargoState == IncidentCargoState.Route)
            item.Left = trip.TripStops.Where(stop => stop.Status is not (TripStopStatus.Done or TripStopStatus.Skipped)).OrderBy(stop => stop.Seq).ToList();
        return item;
    }

    private async Task<List<Mission>> MissionsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var missions = await db.Missions.Include(mission => mission.ToLocation).Where(mission => ids.Contains(mission.Id)).ToListAsync(ct);
        return missions.OrderBy(mission => mission.SlotNo ?? int.MaxValue).ThenBy(mission => mission.MissionCode, StringComparer.Ordinal).ToList();
    }

    private Task<Trip?> TripAsync(Guid id, CancellationToken ct) => db.TripsWithCargo().SingleOrDefaultAsync(trip => trip.Id == id, ct);

    private Task<Trip?> ActiveTripAsync(Guid robotId, CancellationToken ct) => db.TripsWithCargo().OpenOfAsync(robotId, ct);

    private static TripStop? PickupStop(Trip trip) => trip.TripStops.OrderBy(stop => stop.Seq).FirstOrDefault(stop => stop.Action == TripStopAction.Pickup);

    private static void TakeCargo(Case item)
    {
        var cargo = TripCargo.Of(item.Trip);
        item.Alert.CargoState = cargo.State;
        (item.Remaining, item.Left, item.Pickup) = (cargo.Remaining, cargo.Left, cargo.Pickup);
    }

    private async Task<Robot?> SpareAsync(Case item, CancellationToken ct) => item.Robot is { } robot ? await db.SpareRobotAsync(robot, item.Trip, ct) : null;

    private async Task<bool> ReadyAsync(Robot robot, Trip? trip, CancellationToken ct) =>
        PlanningContext.IsReady(robot, await db.MinDispatchBatteryAsync(ct)) && !await db.HasRobotWorkAsync(robot.Id, ct) && await db.LastsForRestAsync(robot, trip, ct);

    private static string HumanMode(Alert alert) => alert.AlertType == "WRONG_SLOT" ? "fix" : alert.CargoState switch
    {
        IncidentCargoState.Onboard => "deliver", IncidentCargoState.Pickup => "pickup", _ => "route"
    };

    private static IncidentCargoState Cargo(Alert alert) => alert.CargoState ?? IncidentCargoState.None;

    private static bool TryAfter(string? text, out IncidentAction after)
    {
        after = IncidentAction.Maintenance;
        if (string.IsNullOrWhiteSpace(text)) return true;
        return IncidentRules.TryAction(text, out after) && after is IncidentAction.Maintenance or IncidentAction.Charge;
    }

    private static IncidentTimelineEventType Event(bool system) => system ? IncidentTimelineEventType.AutoResolved : IncidentTimelineEventType.ActionRequested;

    // ---------- Writing ----------

    private void LinkMissions(Alert alert, IReadOnlyList<Mission> missions, DateTime now)
    {
        var linked = alert.AlertMissions.Select(link => link.MissionId).ToHashSet();
        foreach (var mission in missions.Where(value => linked.Add(value.Id)))
            alert.AlertMissions.Add(new AlertMission { AlertId = alert.Id, MissionId = mission.Id, CreatedAt = now });
    }

    private void Note(Alert alert, IncidentTimelineEventType type, string? text, Work work, IncidentAction? action = null, IncidentPhase? fromPhase = null,
        IncidentPhase? toPhase = null, string? payload = null, bool system = false)
    {
        var entry = new AlertTimelineEntry
        {
            Id = Guid.NewGuid(), AlertId = alert.Id, EventType = type, Action = action, FromPhase = fromPhase, ToPhase = toPhase,
            ActorUserId = system || type is IncidentTimelineEventType.Detected or IncidentTimelineEventType.Suggested ? null : work.ActorId,
            Note = text is null ? null : ClientText.Limit(text, 2000), PayloadJson = payload,
            // Entries of one request keep their order when read back.
            OccurredAt = work.Now.AddMicroseconds(work.Sequence++)
        };
        alert.TimelineEntries.Add(entry);
        db.AlertTimelineEntries.Add(entry);
    }

    private static void Audit(Work work, Alert alert, string action, bool system = false, string? text = null) =>
        work.Audits.Add(new ActivityLog
        {
            UserId = system ? null : work.ActorId, Timestamp = work.Now, Action = action, TargetObject = $"Alert:{alert.AlertCode}", ZoneId = alert.ZoneId, DisplayText = text
        });

    private async Task<Work> StartAsync(Guid? actorId, CancellationToken ct)
    {
        var name = actorId is { } id ? await db.Users.AsNoTracking().Where(user => user.Id == id).Select(user => user.FullName).SingleOrDefaultAsync(ct) : null;
        return new Work(clock.GetUtcNow().UtcDateTime, actorId, name ?? (actorId is null ? SystemName : "Operator"));
    }

    private async Task<IDbContextTransaction?> BeginAsync(CancellationToken ct) =>
        db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, ct) : null;

    private async Task FinishAsync(IDbContextTransaction? transaction, Case item, Work work, bool created, CancellationToken ct)
    {
        var alert = item.Alert;
        if (!created) alert.Version++;
        db.RobotCommandOutbox.AddRange(work.Commands);
        db.ActivityLogs.AddRange(work.Audits);
        db.ActivityLogs.AddRange(work.Feed);
        await db.SaveChangesAsync(ct);
        if (transaction is null) return;
        await transaction.CommitAsync(ct);
        var floor = alert.ZoneId is { } alertZone ? await db.Zones.AsNoTracking().Where(zone => zone.Id == alertZone).Select(zone => zone.Code).SingleAsync(ct) : null;
        await PublishAsync(item, work, floor, created, ct);
        // Nobody asked: what the system did by itself is announced as a toast instead of in a response (docs/06 6.3 #4).
        if (work.ActorId is null && toasts is not null)
            foreach (var message in work.Messages) await toasts.ToastAsync(floor, message.Message, message.Kind, "SC-16", ct);
        if (work.Requeued && plans is not null && alert.ZoneId is { } zoneId) await DraftAfterRequeueAsync(alert, zoneId, ct);
        if (plans is not null && floor is not null)
            foreach (var id in work.LeftQueue) await plans.RefreshDraftAsync(null, floor, "Lập lại vì có đơn rời hàng chờ", id, ct);
    }

    /// <summary>REQUEUE of resolve(): the system drafts a plan for the missions sent back, or takes them into the draft that waits.</summary>
    private async Task DraftAfterRequeueAsync(Alert alert, Guid zoneId, CancellationToken ct)
    {
        const string reason = "Tự soạn vì có đơn được trả về";
        var floor = await db.Zones.AsNoTracking().Where(zone => zone.Id == zoneId).Select(zone => zone.Code).SingleAsync(ct);
        var drafts = db.DispatchPlans.Where(plan => plan.ZoneId == zoneId && plan.Status == DispatchPlanStatus.Draft);
        var made = await drafts.AnyAsync(ct) ? await plans!.IncludeNewMissionsAsync(floor, reason, ct) : (await plans!.CreateDraftAsync(null, floor, ct, reason)).IsSuccess;
        if (!made || !await drafts.AnyAsync(plan => plan.Trips.Count > 0, ct)) return;
        db.AlertTimelineEntries.Add(new AlertTimelineEntry
        {
            Id = Guid.NewGuid(), AlertId = alert.Id, EventType = IncidentTimelineEventType.Suggested, OccurredAt = clock.GetUtcNow().UtcDateTime,
            Note = "Hệ thống tự soạn kế hoạch cho các đơn vừa trả về, chờ Operator phát lệnh"
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task PublishAsync(Case item, Work work, string? floor, bool created, CancellationToken ct)
    {
        var alert = item.Alert;
        if (item.Robot is { } robot) work.Robots.Add(robot.RobotCode);
        if (incidentRealtime is not null)
        {
            var update = new IncidentRealtimeUpdate(alert.AlertCode, alert.AlertType, DatabaseNames.Of(alert.Status), DatabaseNames.Of(alert.Phase ?? IncidentPhase.Decide), item.Robot?.RobotCode, work.Robots.ToList());
            if (created) await incidentRealtime.PublishCreatedAsync(floor, update, ct);
            else await incidentRealtime.PublishUpdatedAsync(floor, update, ct);
        }
        if (floor is null) return;
        if (missionRealtime is not null && work.Missions.Count > 0)
        {
            var missions = await db.Missions.AsNoTracking().Where(mission => work.Missions.Contains(mission.Id))
                .Select(mission => new { mission.Id, mission.Status, mission.SlotNo, RobotId = mission.Trip == null ? (Guid?)null : mission.Trip.RobotId }).ToListAsync(ct);
            foreach (var mission in missions)
                await missionRealtime.PublishTaskUpdatedAsync(floor, new MissionRealtimeUpdate(mission.Id, DatabaseNames.Of(mission.Status), mission.RobotId, mission.SlotNo, alert.AlertCode), ct);
            if (work.LeftQueue.Count > 0 || missions.Any(mission => mission.Status == MissionStatus.Rescheduled))
                await missionRealtime.PublishQueueChangedAsync(floor, await db.CountWaitingAsync(alert.ZoneId!.Value, ct), ct);
        }
        if (tripRealtime is not null)
            foreach (var id in work.Trips)
            {
                var trip = await db.Trips.AsNoTracking().Include(value => value.TripStops).Include(value => value.Missions).SingleAsync(value => value.Id == id, ct);
                var stops = trip.TripStops.OrderBy(stop => stop.Seq).ToList();
                await tripRealtime.PublishUpdatedAsync(floor, new TripRealtimeUpdate(trip.Id, stops.FirstOrDefault(stop => stop.Status is TripStopStatus.Pending or TripStopStatus.Arrived)?.Seq,
                    stops.Select(stop => new TripRealtimeStop(stop.Seq, DatabaseNames.Of(stop.Action), DatabaseNames.Of(stop.Status))).ToList(),
                    trip.Missions.OrderBy(mission => mission.SlotNo).Select(mission => new TripRealtimeSlot(mission.Id, mission.SlotNo, DatabaseNames.Of(mission.Status))).ToList()), ct);
            }
        if (activityRealtime is not null)
            await activityRealtime.PublishAsync(floor, new ActivityRealtimeEvent(work.Now, created ? "INCIDENT_RAISED" : "INCIDENT_UPDATED", $"Alert:{alert.AlertCode}", work.ActorId), ct);
    }

    private sealed class Case(Alert alert)
    {
        public Alert Alert { get; } = alert;
        public Robot? Robot { get; init; }
        public Trip? Trip { get; set; }
        public List<Mission> Remaining { get; set; } = [];
        /// <summary>All missions the incident has been about, delivered or not.</summary>
        public IReadOnlyList<Mission> Linked { get; init; } = [];
        /// <summary>Stops of a scheduled route not passed yet.</summary>
        public List<TripStop> Left { get; set; } = [];
        public Location? Pickup { get; set; }
        public bool AsFault { get; set; }
        /// <summary>Nobody has said yet where the cargo is after messages of the robot got lost.</summary>
        public bool Unsure { get; set; }
        public string? StopLocation { get; init; }
    }

    private sealed class Work(DateTime now, Guid? actorId, string who)
    {
        public DateTime Now { get; } = now;
        public Guid? ActorId { get; } = actorId;
        public string Who { get; } = who;
        public long Sequence { get; set; }
        public List<IncidentMessage> Messages { get; } = [];
        public List<RobotCommandOutbox> Commands { get; } = [];
        public List<ActivityLog> Audits { get; } = [];
        public List<ActivityLog> Feed { get; } = [];
        public HashSet<Guid> Missions { get; } = [];
        public HashSet<Guid> Trips { get; } = [];
        public HashSet<string> Robots { get; } = new(StringComparer.Ordinal);
        public bool Requeued { get; set; }
        /// <summary>Missions that waited and no longer do: a draft with them is planned again.</summary>
        public List<Guid> LeftQueue { get; } = [];
        public void Toast(string message, string kind = "") => Messages.Add(new IncidentMessage(message, kind));
    }
}
