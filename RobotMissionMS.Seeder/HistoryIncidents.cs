using System.Text.Json;
using RobotMissionMS.Business.Features.Incidents;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Seeder;

// What goes wrong and how it ends: same rows, order and words as IncidentCommandService.
public sealed partial class HistoryDataSeeder
{
    // ---------- On the way ----------

    /// <summary>B3: the second try works. Returns the seconds the robot stood still.</summary>
    private int Obstacle(Trip trip, DateTime at)
    {
        const string type = "OBSTACLE";
        var robot = trip.Robot.RobotCode;
        var steps = IncidentRules.SelfSteps[type];
        var alert = Raise(type, at, trip, IncidentCargoState.Onboard, trip.Missions, self: true);
        Note(alert, at.AddSeconds(IncidentRules.SelfSeconds), IncidentTimelineEventType.PhaseChanged, $"Lần 1/{IncidentRules.SelfMax}: {steps[0]} → chưa được", from: IncidentPhase.Self, to: IncidentPhase.Self);
        Note(alert, at.AddSeconds(IncidentRules.SelfSeconds + 5), IncidentTimelineEventType.Suggested, $"{robot} báo đã gỡ {IncidentRules.TypeName(type).ToLowerInvariant()} ({type})", payload: IncidentFlags.ClearedPayload);
        alert.Version += 2;
        Close(alert, at.AddSeconds(2 * IncidentRules.SelfSeconds), null, $"{robot} tự xử lý thành công sau 2 lần ({steps[1].ToLowerInvariant()}), tiếp tục chuyến", null,
            $"Lần 2/{IncidentRules.SelfMax}: {steps[1]} → thành công, tiếp tục chuyến", "INCIDENT_SELF_FIXED", IncidentPhase.Self);
        return 2 * IncidentRules.SelfSeconds + 2;
    }

    /// <summary>B5: the robot goes on driving without a connection, so the trip loses no time.</summary>
    private void Offline(Random random, Trip trip, DateTime at, bool minutes)
    {
        var by = OnDuty(trip.Zone.Code, at).Main;
        var alert = Raise("DISCONNECTED", at.AddSeconds(5), trip, IncidentCargoState.Onboard, trip.Missions, IncidentAction.WaitConn);
        if (minutes)
        {
            Note(alert, at.AddSeconds(random.Next(20, 45)), IncidentTimelineEventType.ActionRequested, $"{by.FullName} chọn chờ robot kết nối lại", IncidentAction.WaitConn, by: by);
            alert.Version++;
        }
        Close(alert, at.AddSeconds(minutes ? random.Next(65, 205) : random.Next(9, 20)), null, "Robot kết nối lại, tiếp tục chuyến", IncidentAction.WaitConn, "Robot kết nối lại, tự đóng sự cố");
    }

    /// <summary>B2: the robot restarts with cargo on board. A colleague takes the cargo and walks; the robot goes to maintenance.</summary>
    private void DeliverByHand(Random random, Trip trip, DateTime at)
    {
        var (by, colleague) = OnDuty(trip.Zone.Code, at);
        var robot = trip.Robot.RobotCode;
        var missions = trip.Missions.OrderBy(mission => mission.SlotNo).ToList();
        var alert = Raise("FAULT", at, trip, IncidentCargoState.Onboard, missions, IncidentAction.Human);
        Note(alert, at, IncidentTimelineEventType.Suggested, Restarted(trip));

        at = at.AddSeconds(random.Next(35, 80));
        (alert.AssignedToUserId, alert.AssignedToName, alert.AssignedAt) = (colleague.Id, colleague.FullName, at);
        Note(alert, at, IncidentTimelineEventType.ActionRequested, $"{by.FullName} cử {colleague.FullName} tới chỗ robot, lấy hàng trong robot và giao các điểm còn lại bằng tay", IncidentAction.Human,
            IncidentPhase.Decide, IncidentPhase.Human, by, JsonSerializer.Serialize(new { assignee = colleague.FullName }));
        (alert.Phase, alert.Version) = (IncidentPhase.Human, alert.Version + 1);
        Log(at, "INCIDENT_HUMAN_SENT", $"Alert:{alert.AlertCode}", alert.ZoneId, by);

        at = at.AddSeconds(random.Next(240, 340));
        if (missions.Where(marked.Contains).Max(mission => mission.DeadlineAt) is { } deadline && at < deadline.AddSeconds(80)) at = deadline.AddSeconds(random.Next(80, 140));
        foreach (var mission in missions)
        {
            (mission.CompletedAt, mission.OnboardSince) = (at, null);
            Move(mission, MissionStatus.CompletedByHuman, at, by, $"{alert.AlertCode}: {colleague.FullName} giao tay");
            AddAttempt(mission, trip, null, at, "HUMAN", at);
        }
        foreach (var stop in trip.TripStops.Where(stop => stop.Status != TripStopStatus.Done)) (stop.Status, stop.DepartedAt) = (TripStopStatus.Done, at);
        (trip.Status, trip.CompletedAt) = (TripStatus.Aborted, at);
        Close(alert, at, by, $"{colleague.FullName} đã giao tay {missions.Count} điểm (COMPLETED_BY_HUMAN), thu hồi hàng còn sót trong {robot}; {robot} chuyển sang bảo trì", IncidentAction.HumanDone,
            $"{by.FullName} xác nhận đã giao tay xong; robot chuyển sang bảo trì", "INCIDENT_RESOLVED", IncidentPhase.Human, payload: JsonSerializer.Serialize(new { after = "MAINTENANCE" }));
        Repair(random, trip, at);
    }

    // ---------- At a stop ----------

    /// <summary>B1: the robot restarts before the cargo is loaded; a free robot of the same type gets the whole trip. False without such a robot.</summary>
    private async Task<bool> HandOverAsync(Random random, Trip trip, DateTime at, CancellationToken ct)
    {
        var spare = machines.Values.FirstOrDefault(value => value.Robot.Id != trip.RobotId && value.Robot.ZoneId == trip.ZoneId && value.Robot.RobotTypeId == trip.Robot.RobotTypeId && value.Free <= at);
        if (spare is null) return false;
        var (robot, other) = (trip.Robot.RobotCode, spare.Robot.RobotCode);
        var missions = trip.Missions.OrderBy(mission => mission.SlotNo).ToList();
        var alert = Raise("FAULT", at, trip, IncidentCargoState.Pickup, missions, IncidentAction.Reassign, spare: spare.Robot);
        Note(alert, at, IncidentTimelineEventType.Suggested, "B1: còn robot cùng loại rảnh, hệ thống tự giao cả chuyến cho robot đó, chạy lại từ điểm lấy");

        var plan = trip.PlanId;
        var again = AddTrip((await TripCodesAsync(1, ct))[0], TripKind.Reassign, spare, at, missions, StopsOf(missions), replaces: trip);
        again.PlanId = plan;
        foreach (var mission in missions) Move(mission, MissionStatus.Assigned, at, null, $"{alert.AlertCode}: giao lại cho {other}");
        (trip.Status, trip.CompletedAt) = (TripStatus.Aborted, at);
        Close(alert, at, null, $"Giao lại cả chuyến ({missions.Count} điểm) cho {other}, robot thay thế lấy lại hàng ở {missions[0].FromLocation!.Name}; {robot} chuyển sang bảo trì", IncidentAction.Reassign,
            $"Hệ thống giao lại cho {other}", "INCIDENT_RESOLVED", to: null);
        Note(alert, at, IncidentTimelineEventType.Suggested, Restarted(trip));
        LogDispatch(again, missions.Count, null);
        Repair(random, trip, at);
        await RunAsync(random, again, HistoryStory.None, ct);
        return true;
    }

    /// <summary>A5: the last compartment is still empty when the loading time is over. Returns the time the robot is loaded.</summary>
    private DateTime StoreSlow(Random random, Trip trip, TripStop stop, bool answered)
    {
        var at = stop.ArrivedAt!.Value.AddSeconds(floors[trip.Zone.Code].Planning.Settings.StopSeconds);
        var missing = trip.Missions.MaxBy(mission => mission.SlotNo)!;
        var alert = Raise("PICKUP_SHORT", at, trip, IncidentCargoState.Pickup, [missing], IncidentAction.WaitMore, $"hết thời gian xếp hàng mà ngăn {missing.SlotNo} chưa có hàng");
        if (!answered)
        {
            at = at.AddSeconds(random.Next(10, 23));
            Close(alert, at, null, $"{stop.Location.Name} đã xếp đủ hàng, {trip.Robot.RobotCode} đi giao", null);
            return at;
        }
        at = at.AddSeconds(random.Next(18, 50));
        var by = OnDuty(trip.Zone.Code, at).Main;
        Close(alert, at, by, $"{by.FullName} chọn chờ thêm, kho xếp nốt hàng", IncidentAction.WaitMore);
        return at.AddSeconds(random.Next(20, 60));
    }

    /// <summary>A1: nobody takes the goods in time. The Operator lets the robot wait and somebody comes, or sends it on with the cargo. Returns the time it leaves.</summary>
    private DateTime NobodyThere(Random random, Trip trip, TripStop stop, bool wait)
    {
        var missions = trip.Missions.Where(mission => mission.ToLocationId == stop.LocationId).OrderBy(mission => mission.SlotNo).ToList();
        var limit = missions.Max(mission => mission.MissionType.WaitTimeoutSec);
        var at = stop.ArrivedAt!.Value.AddSeconds(limit);
        var alert = Raise("NOT_RECEIVED", at, trip, IncidentCargoState.Onboard, missions, IncidentAction.GoOn,
            $"{stop.Location.Name} chưa lấy hàng sau {limit / 60}:{limit % 60:00}, cảm biến {string.Join(", ", missions.Select(mission => $"ngăn {mission.SlotNo}"))} vẫn còn hàng", stop: stop.Location.Code);
        var by = OnDuty(trip.Zone.Code, at).Main;
        at = at.AddSeconds(random.Next(18, 75));
        if (wait)
        {
            Close(alert, at, by, $"{by.FullName} chọn chờ thêm {IncidentRules.NotReceivedExtraSeconds / 60} phút, robot đứng chờ tiếp", IncidentAction.WaitMore);
            return Unload(random, trip, stop, at.AddSeconds(random.Next(25, 95)));
        }
        Close(alert, at, by, $"{by.FullName} cho robot đi tiếp; ngăn còn hàng ghi DELIVERY_FAILED (người nhận vắng)", IncidentAction.GoOn);
        foreach (var mission in missions) Apply(trip, TripExecutionEventType.DeliveryFailed, at, stop, mission);
        return at.AddSeconds(1);
    }

    // ---------- The system itself ----------

    /// <summary>E3: closed by the Operator, or (by is null) left open for the next plan.</summary>
    private Alert AiDown(Random random, DateTime at, User? by)
    {
        var alert = Raise("AI_DOWN", at, null, IncidentCargoState.None, [], IncidentAction.Notify);
        if (by is not null) Close(alert, at.AddSeconds(random.Next(15, 60)), by, "Operator đã ghi nhận", IncidentAction.Notify, $"{by.FullName} ghi nhận", "INCIDENT_RESOLVED", to: null);
        return alert;
    }

    private void AiBack(Alert alert, DateTime at) => Close(alert, at, null, "AI dispatcher hoạt động lại, robot đi theo cách xếp của AI", null, "AI dispatcher phản hồi lại, tự đóng sự cố");

    /// <summary>E1: the only waste robot is in maintenance since the evening before. Returns the time the round starts.</summary>
    private DateTime LateRound(MissionScheduleRun run, MissionSchedule schedule, Machine machine, DateTime slot, Random random)
    {
        var robot = $"Robot:{machine.Robot.RobotCode}";
        var evening = slot.AddHours(-9).AddMinutes(random.Next(20, 35)).AddSeconds(random.Next(60));
        Log(evening, "ROBOT_MAINTENANCE_ENTERED", robot, null, OnDuty(schedule.Zone.Code, evening).Main);

        var late = slot.AddMinutes(15).AddSeconds(random.Next(3, 12));
        var alert = Raise("SCHEDULE_LATE", late, null, IncidentCargoState.None, [], IncidentAction.Notify, $"lịch {schedule.ScheduleCode} chờ quá 15 phút, chưa có robot rảnh và đủ pin", scenario: "E1", zone: schedule.Zone);
        (run.LateAt, run.LateAlertId, run.FailureReason) = (late, alert.Id, "NO_ELIGIBLE_ROBOT");
        Log(late, "SCHEDULE_RUN_LATE", $"ScheduleRun:{run.Id:D}", schedule.ZoneId, kind: "warn", text: $"Lịch {schedule.ScheduleCode} chờ quá 15 phút, chưa có robot");
        var by = OnDuty(schedule.Zone.Code, late).Main;
        Close(alert, late.AddSeconds(random.Next(20, 90)), by, "Operator đã ghi nhận", IncidentAction.Notify, $"{by.FullName} ghi nhận", "INCIDENT_RESOLVED", to: null);

        var back = slot.AddMinutes(27).AddSeconds(random.Next(10, 90));
        Log(back, "ROBOT_BACK_IN_SERVICE", robot, null, by);
        return back.AddSeconds(random.Next(4, 14));
    }

    // ---------- Writing ----------

    private static string Restarted(Trip trip) => $"Robot khởi động lại giữa chuyến {trip.TripCode}, mất lệnh đang chạy: giao lại, đưa về hàng đợi hoặc người làm thay";

    /// <summary>The robot is back after one to two hours, charged.</summary>
    private void Repair(Random random, Trip trip, DateTime at)
    {
        var back = at.AddMinutes(random.Next(80, 115)).AddSeconds(random.Next(60));
        var machine = machines[trip.RobotId];
        (machine.Free, machine.Battery) = (back, 100);
        Log(back, "ROBOT_BACK_IN_SERVICE", $"Robot:{trip.Robot.RobotCode}", null, OnDuty(trip.Zone.Code, back).Main);
    }

    /// <summary>A new incident: with a reason it is an alert of a stop or a round (raiseAlert), without one the policy proposes (raiseIncident).</summary>
    private Alert Raise(string type, DateTime at, Trip? trip, IncidentCargoState cargo, IEnumerable<Mission> missions, IncidentAction? proposal = null, string? why = null, bool self = false, string? stop = null,
        string? scenario = null, Zone? zone = null, Robot? spare = null)
    {
        var severity = IncidentRules.Severity(type);
        var alert = new Alert { Id = Guid.NewGuid(), AlertCode = Code("SC"), AlertType = type, ScenarioCode = scenario, Category = IncidentRules.Category(type), Severity = severity, Status = AlertStatus.Open,
            Phase = self ? IncidentPhase.Self : IncidentPhase.Decide, CargoState = cargo, SuggestedAction = proposal, ReplacementRobotId = spare?.Id, ZoneId = trip?.ZoneId ?? zone?.Id, RobotId = trip?.RobotId, TripId = trip?.Id,
            CreatedAt = at, Message = $"Phát hiện: {IncidentRules.TypeName(type)}" + (why is null ? $" ({IncidentRules.SeverityName(severity)}), tạo cảnh báo" : $" · {why}") };
        db.Add(alert);
        foreach (var mission in missions.ToList()) db.Add(new AlertMission { AlertId = alert.Id, MissionId = mission.Id, CreatedAt = at });

        // engine.js keeps no line for AI_DOWN.
        var silent = type == "AI_DOWN";
        Note(alert, at, IncidentTimelineEventType.Detected, silent ? null : alert.Message, to: alert.Phase, payload: IncidentFlags.Payload(new IncidentFlags.Detection(stop, self ? false : null, null)));
        if (self) Note(alert, at, IncidentTimelineEventType.Suggested, $"{trip!.Robot.RobotCode} dừng lại và tự xử lý (tối đa {IncidentRules.SelfMax} lần)");
        else if (!silent) Note(alert, at, IncidentTimelineEventType.Suggested, $"{(why is null ? "Policy đề xuất" : "Đề xuất")}: {IncidentRules.ActionLabel(type, proposal!.Value)}{(spare is null ? "" : " → " + spare.RobotCode)}", proposal);
        Log(at, self ? "INCIDENT_SELF_FIXING" : why is null ? "INCIDENT_RAISED" : "INCIDENT_ALERT", $"Alert:{alert.AlertCode}", alert.ZoneId);
        return alert;
    }

    private void Close(Alert alert, DateTime at, User? by, string resolution, IncidentAction? action, string? line = null, string audit = "INCIDENT_CLOSED", IncidentPhase? from = null,
        IncidentPhase? to = IncidentPhase.Done, string? payload = null)
    {
        Note(alert, at, by is null ? IncidentTimelineEventType.AutoResolved : IncidentTimelineEventType.ActionRequested, line ?? resolution, action, from, to, by, payload);
        (alert.Status, alert.Phase, alert.ResolvedAt, alert.ResolutionNote) = (AlertStatus.Resolved, IncidentPhase.Done, at, resolution);
        (alert.ResolvedByUserId, alert.AutoResolvedAt, alert.Version) = (by?.Id, by is null ? at : null, alert.Version + 1);
        Log(at, audit, $"Alert:{alert.AlertCode}", alert.ZoneId, by);
    }

    /// <summary>Lines of one moment keep their order, as in IncidentCommandService.</summary>
    private void Note(Alert alert, DateTime at, IncidentTimelineEventType type, string? text, IncidentAction? action = null, IncidentPhase? from = null, IncidentPhase? to = null, User? by = null, string? payload = null) =>
        db.Add(new AlertTimelineEntry { Id = Guid.NewGuid(), AlertId = alert.Id, EventType = type, Action = action, FromPhase = from, ToPhase = to, ActorUserId = by?.Id, Note = text, PayloadJson = payload,
            OccurredAt = at.AddMicroseconds(alert.TimelineEntries.Count(entry => entry.OccurredAt >= at && entry.OccurredAt < at.AddMilliseconds(1))) });
}
