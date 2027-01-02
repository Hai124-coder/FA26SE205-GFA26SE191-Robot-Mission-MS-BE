using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Seeder;

/// <summary>
/// Operational data of the mock at start-up (seed() and warm() in engine.js). Times are shifted so that the
/// mock clock 09:12 equals the moment of the run. No RobotCommandOutbox row is written: no robot receives a command.
/// Nothing is left running: every trip is finished and NV-0110 waits for its appointment, so the robots match a freshly started Webots.
/// </summary>
public sealed class DemoDataSeeder(RobotMissionDbContext db)
{
    private const int MockNow = 9 * 3600 + 12 * 60;
    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);
    private readonly DateTime now = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private DateTime T(int mockSeconds) => now.AddSeconds(mockSeconds - MockNow);
    private static int Clock(string hhmm) => int.Parse(hhmm[..2]) * 3600 + int.Parse(hhmm[3..]) * 60;

    private sealed record MissionSpec(string Code, string Type, string Dest, MissionPriority Priority, string Trip, string Batch,
        int Created, int Released, int? Done, string? Deadline, string Item, int Quantity, int Slot);

    private static readonly MissionSpec[] Deliveries =
    [
        new("NV-0101", "MEDICINE_DELIVERY", "F2-WARD-A", MissionPriority.Normal, "CH-01", "NH-001", 27000, 27060, 27720, null, "TH-PARA", 20, 1),
        new("NV-0102", "MEDICINE_DELIVERY", "F2-PEDS", MissionPriority.Normal, "CH-01", "NH-001", 27000, 27060, 28260, "07:55", "TH-AMOX", 15, 2),
        new("NV-0103", "MEDICINE_DELIVERY", "F2-ICU", MissionPriority.Urgent, "CH-02", "NH-001", 27000, 27060, 27480, "07:45", "TH-NORA", 20, 1),
        new("NV-0104", "SUPPLY_DELIVERY", "F2-SURG", MissionPriority.Normal, "CH-03", "NH-001", 27000, 27060, 28100, null, "VT-TBANG", 10, 1),
        new("NV-0105", "SUPPLY_DELIVERY", "F2-RESP", MissionPriority.Normal, "CH-03", "NH-001", 27000, 27060, 28300, "07:50", "VT-GAC", 40, 2),
        new("NV-0106", "MEDICINE_DELIVERY", "F3-OBS", MissionPriority.Normal, "CH-04", "NH-002", 29700, 29760, 30500, null, "TH-NACL", 8, 1),
        new("NV-0107", "MEDICINE_DELIVERY", "F3-SURG-A", MissionPriority.Normal, "CH-04", "NH-002", 29700, 29760, 30300, "08:30", "TH-CEFT", 30, 2),
        new("NV-0108", "SUPPLY_DELIVERY", "F3-OR", MissionPriority.Normal, "CH-05", "NH-002", 29700, 29760, 30600, "08:45", "VT-TBANG", 15, 1),
        new("NV-0109", "SUPPLY_DELIVERY", "F3-ENDO", MissionPriority.Normal, "CH-05", "NH-002", 29700, 29760, null, null, "VT-GANG-M", 11, 2),
        new("NV-0110", "MEDICINE_DELIVERY", "F3-ORTHO", MissionPriority.Normal, "", "", MockNow - 120, MockNow, null, "09:50", "TH-PARA", 30, 1)
    ];

    private static readonly (string Code, string Robot, string Plan, int Start, int End)[] Trips =
    [
        ("CH-01", "MED-01", "L-001", 27060, 28260), ("CH-02", "MED-02", "L-002", 27060, 27480), ("CH-03", "SUP-01", "L-003", 27060, 28300),
        ("CH-04", "MED-03", "L-004", 29760, 30500), ("CH-05", "SUP-02", "L-005", 29760, 31000)
    ];

    private static readonly (string Code, string Type, string Floor, string Time, int[] Days)[] Schedules =
    [
        ("LD-01", "WASTE_COLLECTION", "F2", "07:00", [1, 2, 3, 4, 5, 6, 7]), ("LD-02", "WASTE_COLLECTION", "F2", "14:00", [1, 2, 3, 4, 5, 6, 7]),
        ("LD-03", "CORRIDOR_CLEANING", "F2", "09:12", [1, 2, 3, 4, 5, 6, 7]), ("LD-04", "WASTE_COLLECTION", "F3", "09:20", [1, 2, 3, 4, 5, 6, 7]),
        ("LD-05", "CORRIDOR_CLEANING", "F3", "20:00", [1, 4])
    ];

    public async Task RunAsync()
    {
        if (await db.DispatchPlans.AnyAsync(x => x.PlanCode == "L-001"))
        {
            Console.WriteLine("Demo data already present (plan L-001). Nothing added.");
            return;
        }
        var robots = await db.Robots.Include(x => x.RobotType).ToDictionaryAsync(x => x.RobotCode);
        var users = await db.Users.Where(x => x.DeletedAt == null).ToDictionaryAsync(x => x.Username);
        var zones = await db.Zones.ToDictionaryAsync(x => x.Code);
        var locations = await db.Locations.ToDictionaryAsync(x => x.Code);
        var types = await db.MissionTypes.ToDictionaryAsync(x => x.Code);
        var items = await db.Items.ToDictionaryAsync(x => x.Code);
        var maps = await db.MapVersions.Where(x => x.Status == MapVersionStatus.Published).ToDictionaryAsync(x => x.ZoneId);
        Require(ReferenceCatalog.Robots.All(x => robots.ContainsKey(x.Code)) && ReferenceCatalog.Accounts.All(x => users.ContainsKey(x.Username))
            && ReferenceCatalog.Floors.All(x => zones.ContainsKey(x.Code) && maps.ContainsKey(zones[x.Code].Id))
            && ReferenceCatalog.Floors.SelectMany(x => ReferenceCatalog.Locations(x.Code)).All(x => locations.ContainsKey(x.Code)),
            "Reference data is incomplete. Run --apply first.");
        Require(!await db.Trips.AnyAsync(x => x.Status != TripStatus.Completed && x.Status != TripStatus.Aborted)
            && !await db.ChargingSessions.AnyAsync(x => x.Status == ChargingSessionStatus.Queued || x.Status == ChargingSessionStatus.Charging),
            "There are open trips or charging sessions. Demo data would conflict with them.");
        var mai = users["Operator1"];
        // Each floor has its own operator: F3 data is done by Operator2, never by the F2 operator.
        Guid By(string floor) => (floor == "F3" ? users["Operator2"] : mai).Id;

        // Robots as the mock shows them at 09:12.
        foreach (var spec in ReferenceCatalog.Robots)
        {
            var robot = robots[spec.Code];
            (robot.CurrentX, robot.CurrentY) = ReferenceDataSeeder.HomePosition(spec.Code, spec.Home,
                ReferenceCatalog.Locations(spec.Floor).Single(x => x.Code == spec.Home));
            robot.Battery = spec.Battery;
            robot.State = spec.Code == "CLEAN-02" ? RobotState.Charging : RobotState.Available;
            robot.AwaitingFirstConnection = false;
            robot.SuspendRequestedAt = null;
            robot.IsConnected = true;
            robot.LastHeartbeatAt = now;
        }
        var cleanStation = await db.ChargingStations.SingleAsync(x => x.LocationId == locations["F3-CLEAN"].Id);
        db.ChargingSessions.Add(new ChargingSession { Id = Guid.NewGuid(), RobotId = robots["CLEAN-02"].Id, ChargingStationId = cleanStation.Id,
            QueuedAt = T(MockNow - 240), StartedAt = T(MockNow - 240), BatteryAtStart = 49, Status = ChargingSessionStatus.Charging });
        mai.LastLoginAt ??= T(Clock("07:25"));
        users["Operator2"].LastLoginAt ??= T(Clock("17:42") - 86400);
        users["Supervisor1"].LastLoginAt ??= T(Clock("08:20"));
        users["Admin12345"].LastLoginAt ??= T(Clock("08:38"));
        await db.SaveChangesAsync();

        // Import lots.
        var batches = new Dictionary<string, Batch>();
        foreach (var (code, file, floor, at, count) in new[] { ("NH-001", "nhu-cau-dot-7h20.xlsx", "F2", 26880, 5), ("NH-002", "nhu-cau-dot-8h10.xlsx", "F3", 29640, 4) })
            db.Batches.Add(batches[code] = new Batch { Id = Guid.NewGuid(), BatchCode = code, ZoneId = zones[floor].Id, FileName = file, TotalRows = count,
                AcceptedRows = count, GeneratedMissions = count, Source = BatchSource.Import, Status = BatchStatus.Committed, CreatedByUserId = By(floor),
                CommittedByUserId = By(floor), CreatedAt = T(at), UpdatedAt = T(at), CommittedAt = T(at), TemplateVersion = "RMMS-YC v4" });

        // Released plans, requests, trips and missions.
        var plans = new Dictionary<string, DispatchPlan>();
        // One entry per robot that left. The average of its floor at that moment, and the same with first come, first served.
        foreach (var (code, floor, at, chosen, distance, average, firstCome) in new[]
                 {
                     ("L-001", "F2", 27060, 0, 118m, 702, 861), ("L-002", "F2", 27060, 0, 61m, 702, 861), ("L-003", "F2", 27060, 0, 143m, 702, 861),
                     ("L-004", "F3", 29760, 0, 97m, 690, 744), ("L-005", "F3", 29760, 1, 124m, 690, 744)
                 })
            db.DispatchPlans.Add(plans[code] = new DispatchPlan { Id = Guid.NewGuid(), PlanCode = code, ZoneId = zones[floor].Id, Status = DispatchPlanStatus.Released,
                Source = DispatchPlanSource.Ai, Reason = "Robot sẵn sàng thì tự đi", CreatedAt = T(at), ReleasedAt = T(at), ManualEditCount = chosen,
                EstimatedDistanceM = distance, LateMinutes = 0, BaselineLateMinutes = 0, AverageDeliverySec = average, BaselineAverageDeliverySec = firstCome, Version = 1 });

        var missions = new Dictionary<string, Mission>();
        var tripRows = new Dictionary<string, Trip>();
        foreach (var t in Trips)
        {
            var plan = plans[t.Plan];
            tripRows[t.Code] = new Trip { Id = Guid.NewGuid(), TripCode = t.Code, ZoneId = plan.ZoneId, RobotId = robots[t.Robot].Id, MapVersionId = maps[plan.ZoneId].Id,
                Kind = TripKind.Delivery, PlanId = plan.Id, Status = TripStatus.Completed, DispatchedByUserId = plan.ReleasedByUserId,
                CreatedAt = T(t.Start), DispatchedAt = T(t.Start), StartedAt = T(t.Start), CompletedAt = T(t.End) };
            db.Trips.Add(tripRows[t.Code]);
        }
        foreach (var m in Deliveries)
        {
            var item = items[m.Item];
            var zone = zones[m.Dest[..2]];
            var by = By(m.Dest[..2]);
            var pickup = locations[ReferenceCatalog.Pickups.Single(x => x.Mission == m.Type && x.Floor == m.Dest[..2]).Location];
            var failed = m.Code == "NV-0109";
            var requestCode = m.Code == "NV-0110" ? "YC-0030" : "YC-00" + m.Code[^2..];
            var imported = m.Batch.Length > 0;
            var planned = m.Trip.Length > 0;
            var request = new Request { Id = Guid.NewGuid(), RequestCode = requestCode, ZoneId = zone.Id, BatchId = imported ? batches[m.Batch].Id : null,
                Source = imported ? BatchSource.Import : BatchSource.Manual, CreatedByUserId = by, CreatedAt = T(m.Created) };
            var weight = item.KgPerUnit!.Value * m.Quantity;
            var mission = new Mission { Id = Guid.NewGuid(), MissionCode = m.Code, MissionTypeId = types[m.Type].Id, ZoneId = zone.Id, BatchId = request.BatchId,
                RequestId = request.Id, RequestCode = requestCode, FromLocationId = pickup.Id, ToLocationId = locations[m.Dest].Id, ItemId = item.Id, Quantity = m.Quantity,
                Priority = m.Priority, DeadlineAt = m.Deadline is null ? null : T(Clock(m.Deadline)), TripId = planned ? tripRows[m.Trip].Id : null, SlotNo = planned ? m.Slot : null,
                Status = m.Done is not null ? MissionStatus.Completed : failed ? MissionStatus.DeliveryFailed : MissionStatus.Pending,
                CreatedByUserId = by, CreatedAt = T(m.Created), CompletedAt = m.Done is { } done ? T(done) : null,
                StartedAt = planned ? T(m.Released) : null, PickedUpAt = planned ? T(m.Released + 60) : null,
                ItemCodeSnapshot = item.Code, ItemNameSnapshot = item.Name, UnitSnapshot = item.Unit, PackagingSnapshot = item.Packaging,
                KgPerUnitSnapshot = item.KgPerUnit, WeightKgSnapshot = weight,
                Note = m.Code == "NV-0110" ? "Giảm đau sau mổ" : m.Priority == MissionPriority.Urgent ? "BS trực ICU yêu cầu: tụt huyết áp" : null };
            if (failed)
            {
                mission.FailReason = MissionFailReason.NoRecipient;
                mission.FailNote = "Người nhận vắng: chờ 5:00 mà cảm biến ngăn 2 vẫn báo còn hàng";
                mission.FailCount = 1;
                mission.ReturnedAt = T(31300);
            }
            db.Requests.Add(request);
            db.Missions.Add(mission);
            missions[m.Code] = mission;
            History(mission, null, MissionStatus.Pending, m.Created, by);
            if (planned)
            {
                History(mission, MissionStatus.Pending, MissionStatus.Assigned, m.Released, null);
                History(mission, MissionStatus.Assigned, MissionStatus.InProgress, m.Released + 60, null);
                History(mission, MissionStatus.InProgress, mission.Status, m.Done ?? 31000, null, mission.FailNote);
                var timeout = types[m.Type].WaitTimeoutSec;
                db.MissionDeliveryAttempts.Add(new MissionDeliveryAttempt { Id = Guid.NewGuid(), MissionId = mission.Id, AttemptNo = 1, TripId = mission.TripId,
                    RobotId = tripRows[m.Trip].RobotId, SlotNo = m.Slot, ReleasedAt = T(m.Released), ArrivedAt = T(m.Done ?? 30700),
                    ConfirmedAt = T(failed ? 31000 : m.Done!.Value + 25), ConfirmMode = failed ? "TIMEOUT" : "SENSOR", WaitSeconds = failed ? 300 : 25,
                    TimeoutSeconds = timeout, WeightKg = weight, FailNote = failed ? "Người nhận vắng" : null, ReturnedAt = failed ? T(31300) : null });
            }
        }
        await db.SaveChangesAsync();

        // Stops of delivery trips and the matching plan rows.
        foreach (var t in Trips)
        {
            var plan = plans[t.Plan];
            var ordered = Deliveries.Where(x => x.Trip == t.Code).OrderBy(x => x.Done ?? 31000).ToList();
            var pickupId = missions[ordered[0].Code].FromLocationId!.Value;
            var planTrip = new DispatchPlanTrip { Id = Guid.NewGuid(), PlanId = plan.Id, RobotId = robots[t.Robot].Id, MapVersionId = maps[plan.ZoneId].Id,
                PickupLocationId = pickupId, Seq = Trips.Where(x => x.Plan == t.Plan).ToList().FindIndex(x => x.Code == t.Code) + 1, EstimatedStartAt = T(t.Start) };
            db.DispatchPlanTrips.Add(planTrip);
            AddStop(t.Code, 1, pickupId, TripStopAction.Pickup, t.Start, t.Start + 60);
            db.DispatchPlanStops.Add(new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = planTrip.Id, Seq = 1, LocationId = pickupId, Action = TripStopAction.Pickup });
            for (var i = 0; i < ordered.Count; i++)
            {
                var m = ordered[i];
                var failed = m.Code == "NV-0109";
                AddStop(t.Code, i + 2, missions[m.Code].ToLocationId!.Value, TripStopAction.Drop, failed ? 30700 : m.Done, failed ? 31000 : (m.Done ?? 0) + 25);
                var stop = new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = planTrip.Id, Seq = i + 2, LocationId = missions[m.Code].ToLocationId!.Value, Action = TripStopAction.Drop };
                db.DispatchPlanStops.Add(stop);
                db.DispatchPlanTasks.Add(new DispatchPlanTask { Id = Guid.NewGuid(), PlanId = plan.Id, MissionId = missions[m.Code].Id, PlanTripId = planTrip.Id,
                    DeliveryPlanStopId = stop.Id, SlotNo = m.Slot, Priority = m.Priority, Status = DispatchPlanTaskStatus.Assigned });
            }
        }
        await db.SaveChangesAsync();

        await SeedSchedulesAsync();
        SeedIncidents();
        SeedLogs();
        SeedFiles();
        await db.SaveChangesAsync();
        Console.WriteLine($"Demo data added: missions={missions.Count}, trips={tripRows.Count}, plans={plans.Count}, schedules={Schedules.Length}, incidents=2, files=3.");
        return;

        void History(Mission mission, MissionStatus? from, MissionStatus to, int at, Guid? by, string? reason = null) =>
            db.MissionStatusHistories.Add(new MissionStatusHistory { Id = Guid.NewGuid(), MissionId = mission.Id, FromStatus = from, ToStatus = to,
                ChangedAt = T(at), ChangedByUserId = by, Reason = reason });

        void AddStop(string trip, int seq, Guid locationId, TripStopAction action, int? arrived, int departed) =>
            db.TripStops.Add(new TripStop { Id = Guid.NewGuid(), TripId = tripRows[trip].Id, Seq = seq, LocationId = locationId, Action = action,
                Status = arrived is null ? TripStopStatus.Pending : TripStopStatus.Done, ArrivedAt = arrived is { } a ? T(a) : null,
                DepartedAt = arrived is null ? null : T(departed) });

        async Task SeedSchedulesAsync()
        {
            var today = DateOnly.FromDateTime(now + Vietnam);
            var localNow = TimeOnly.FromDateTime(now + Vietnam);
            var day = today.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)today.DayOfWeek;
            var pending = new List<MissionScheduleRun>();
            foreach (var s in Schedules)
            {
                var kind = s.Type == "WASTE_COLLECTION" ? LocationKind.WastePoint : LocationKind.Corridor;
                var route = ReferenceCatalog.Locations(s.Floor).Where(x => x.Kind == kind).OrderBy(x => x.PxX).Select(x => x.Code).ToList();
                if (kind == LocationKind.WastePoint) route.Add(s.Floor + "-WASTE");
                var schedule = new MissionSchedule { Id = Guid.NewGuid(), ScheduleCode = s.Code, Name = $"{types[s.Type].Name} {s.Floor} {s.Time}",
                    MissionTypeId = types[s.Type].Id, ZoneId = zones[s.Floor].Id, DaysOfWeek = [.. s.Days], RunTime = TimeOnly.Parse(s.Time), IsActive = true,
                    CreatedByUserId = s.Floor == "F2" ? mai.Id : users["Operator2"].Id, CreatedAt = T(Clock("06:55")) };
                db.MissionSchedules.Add(schedule);
                for (var i = 0; i < route.Count; i++)
                    db.MissionScheduleStops.Add(new MissionScheduleStop { Id = Guid.NewGuid(), ScheduleId = schedule.Id, Seq = i + 1, LocationId = locations[route[i]].Id });

                // Today's automatic slot. ScheduleWorker starts every slot that has passed and has no run row, so slots
                // before "now" are recorded here; otherwise the robots would be sent out as soon as the API starts.
                var slot = DateTime.SpecifyKind(today.ToDateTime(schedule.RunTime) - Vietnam, DateTimeKind.Utc);
                var executed = s.Code == "LD-01";
                if (!executed && (!s.Days.Contains(day) || schedule.RunTime > localNow)) continue;
                var run = new MissionScheduleRun { Id = Guid.NewGuid(), ScheduleId = schedule.Id, ScheduledFor = slot, CreatedAt = now, LastEvaluatedAt = now, CompletedAt = now,
                    Status = executed ? ScheduleRunStatus.MissionCreated : ScheduleRunStatus.Cancelled,
                    FailureReason = executed ? null : "Demo: the slot had passed when the demo data was created.",
                    RouteSnapshot = JsonSerializer.Serialize(new { missionTypeCode = s.Type, floor = schedule.ZoneId,
                        stops = route.Select((code, i) => new { Seq = i + 1, code }) }) };
                pending.Add(run);
                if (!executed) continue;

                const int start = 25200, end = 26340;
                var trip = new Trip { Id = Guid.NewGuid(), TripCode = "CH-06", ZoneId = schedule.ZoneId, RobotId = robots["WASTE-01"].Id,
                    MapVersionId = maps[schedule.ZoneId].Id, Kind = TripKind.Waste, Status = TripStatus.Completed,
                    CreatedAt = T(start), DispatchedAt = T(start), StartedAt = T(start), CompletedAt = T(end) };
                db.Trips.Add(trip);
                tripRows[trip.TripCode] = trip;
                for (var i = 0; i < route.Count; i++)
                    AddStop(trip.TripCode, i + 1, locations[route[i]].Id, TripStopAction.RoutePoint,
                        start + (end - start) * (i + 1) / route.Count, start + (end - start) * (i + 1) / route.Count);
                var mission = new Mission { Id = Guid.NewGuid(), MissionCode = "NV-0099", MissionTypeId = schedule.MissionTypeId, ZoneId = schedule.ZoneId,
                    ScheduleId = schedule.Id, ScheduledFor = slot, ToLocationId = locations[route[^1]].Id, Status = MissionStatus.Completed,
                    Priority = MissionPriority.Normal, TripId = trip.Id, Note = "Từ lịch " + s.Code, CreatedAt = T(start), StartedAt = T(start), CompletedAt = T(end) };
                db.Missions.Add(mission);
                missions[mission.MissionCode] = mission;
                History(mission, null, MissionStatus.Assigned, start, null);
                History(mission, MissionStatus.Assigned, MissionStatus.InProgress, start, null);
                History(mission, MissionStatus.InProgress, MissionStatus.Completed, end, null);
                run.MissionId = mission.Id;
            }
            await db.SaveChangesAsync();
            db.MissionScheduleRuns.AddRange(pending);
            await db.SaveChangesAsync();
        }

        void SeedIncidents()
        {
            var battery = new Alert { Id = Guid.NewGuid(), AlertCode = "SC-001", AlertType = "LOW_BATTERY", ScenarioCode = "B6", Category = AlertCategory.Robot,
                Severity = AlertSeverity.Warning, Status = AlertStatus.Resolved, Phase = IncidentPhase.Done, CargoState = IncidentCargoState.None,
                SuggestedAction = IncidentAction.Charge, ZoneId = zones["F3"].Id, RobotId = robots["SUP-02"].Id, Message = "SUP-02: pin chạm ngưỡng", CreatedAt = T(29400),
                ResolvedAt = T(29460), ResolvedByUserId = By("F3"), ResolutionNote = "Đã gửi đi sạc (Operator chấp nhận đề xuất)" };
            var offline = new Alert { Id = Guid.NewGuid(), AlertCode = "SC-002", AlertType = "DISCONNECTED", ScenarioCode = "B5", Category = AlertCategory.Robot,
                Severity = AlertSeverity.Critical, Status = AlertStatus.Resolved, Phase = IncidentPhase.Done, CargoState = IncidentCargoState.Onboard,
                SuggestedAction = IncidentAction.Reassign, ZoneId = zones["F2"].Id, RobotId = robots["MED-01"].Id, TripId = tripRows["CH-01"].Id, MissionId = missions["NV-0102"].Id,
                ReplacementRobotId = robots["MED-02"].Id, Message = "MED-01: mất kết nối", CreatedAt = T(28010), ResolvedAt = T(28017), AutoResolvedAt = T(28017),
                ResolutionNote = "Robot kết nối lại sau 7 s, tiếp tục chuyến" };
            db.Alerts.AddRange(battery, offline);
            db.AlertMissions.Add(new AlertMission { AlertId = offline.Id, MissionId = missions["NV-0102"].Id, CreatedAt = T(28010) });
            foreach (var (alert, start, end, action, auto) in new[] { (battery, 29400, 29460, IncidentAction.Charge, false), (offline, 28010, 28017, IncidentAction.Reassign, true) })
            {
                db.AlertTimelineEntries.Add(new AlertTimelineEntry { Id = Guid.NewGuid(), AlertId = alert.Id, EventType = IncidentTimelineEventType.Detected, ToPhase = IncidentPhase.Decide, Note = alert.Message, OccurredAt = T(start) });
                db.AlertTimelineEntries.Add(new AlertTimelineEntry { Id = Guid.NewGuid(), AlertId = alert.Id, EventType = IncidentTimelineEventType.Suggested, Action = action, OccurredAt = T(start) });
                db.AlertTimelineEntries.Add(new AlertTimelineEntry { Id = Guid.NewGuid(), AlertId = alert.Id, EventType = auto ? IncidentTimelineEventType.AutoResolved : IncidentTimelineEventType.Resolved,
                    FromPhase = IncidentPhase.Decide, ToPhase = IncidentPhase.Done, ActorUserId = auto ? null : alert.ResolvedByUserId, Note = alert.ResolutionNote, OccurredAt = T(end) });
            }
        }

        void SeedLogs()
        {
            foreach (var (time, who, action, text, target, floor) in new (string, string?, string, string, string, string?)[]
            {
                ("06:55", null, "SYSTEM_STARTED", "Khởi động", "Máy chủ RMMS và MQTT broker sẵn sàng", null),
                ("07:00", null, "SCHEDULE_RUN_MISSION_CREATED", "Chạy lịch định kỳ", "LD-01 · WASTE-01 · 6 điểm", "F2"),
                ("07:30", "Operator1", "IMPORT_COMMITTED", "Nhập lô", "NH-001 · 5 dòng hợp lệ → 5 đơn", "F2"),
                ("07:31", null, "TRIP_DISPATCHED", "Robot nhận chuyến", "MED-01, MED-02, SUP-01 tự nhận 3 chuyến", "F2"),
                ("07:46", null, "INCIDENT_DETECTED", "Sự cố", "SC-002 MED-01 mất kết nối", "F2"),
                ("07:46", null, "INCIDENT_AUTO_RESOLVED", "Đóng sự cố", "SC-002 robot kết nối lại", "F2"),
                ("08:10", "Operator2", "INCIDENT_RESOLVED", "Xử lý sự cố", "SC-001 gửi SUP-02 đi sạc", "F3"),
                ("08:15", "Operator2", "IMPORT_COMMITTED", "Nhập lô", "NH-002 · 4 dòng hợp lệ → 4 đơn", "F3"),
                ("08:15", "Operator2", "TASK_ROBOT_CHOSEN", "Chọn robot cho đơn", "NV-0108 → SUP-02", "F3"),
                ("08:16", null, "TRIP_DISPATCHED", "Robot nhận chuyến", "MED-03, SUP-02 tự nhận 2 chuyến", "F3"),
                ("08:20", "Supervisor1", "LOGIN", "Đăng nhập", "Supervisor1", null),
                ("08:38", "Admin12345", "LOGIN", "Đăng nhập", "Admin12345", null),
                ("08:39", null, "MISSION_DELIVERY_FAILED", "Giao không thành công", "NV-0109 · Khoa Nội soi · ngăn 2 vẫn còn hàng sau 300 s", "F3"),
                ("08:40", "Admin12345", "CONFIGURATION_UPDATED", "Sửa cấu hình", "Ngưỡng pin thấp 25% → 20%", null)
            })
                db.ActivityLogs.Add(new ActivityLog { Timestamp = T(Clock(time)), UserId = who is null ? null : users[who].Id, Action = action, TargetObject = target,
                    ZoneId = floor is null ? null : zones[floor].Id, EventKind = text, DisplayText = $"{text}: {target}" });
            // The backend allows redelivery only after this log exists (docs/06 A10).
            db.ActivityLogs.Add(new ActivityLog { Timestamp = T(31300), Action = "MISSION_CARGO_RETURNED", TargetObject = $"Mission:{missions["NV-0109"].Id:D}",
                ZoneId = zones["F3"].Id, EventKind = "Trả hàng về kho", DisplayText = "Trả hàng về kho: NV-0109" });
        }

        void SeedFiles()
        {
            foreach (var (code, after, from, name, rows) in Files)
            {
                var content = Workbook(rows, now.AddMinutes(after));
                db.HospitalFiles.Add(new HospitalFile { Id = Guid.NewGuid(), FileCode = code, FileName = name, SenderName = from, Content = content, SizeBytes = content.Length,
                    ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", RowCount = rows.Length, ReceivedAt = now.AddMinutes(after) });
            }
        }
    }

    private static readonly (string Code, int AfterMinutes, string From, string Name, (string Request, string Dest, string Item, int Qty, string Priority, int? Deadline, string Note)[] Rows)[] Files =
    [
        ("FILE-1", 0, "Khoa Dược & Kho vật tư", "yeu-cau-dot-9h12.xlsx",
        [
            ("YC-0031", "F2-ICU", "TH-NORA", 30, "URGENT", null, "BS trực ICU yêu cầu: tụt huyết áp"), ("YC-0032", "F2-SURG", "TH-CEFT", 40, "NORMAL", 20, "Kháng sinh trước mổ"),
            ("YC-0033", "F2-CARD", "TH-PARA", 20, "NORMAL", null, "Đơn thuốc mới giường 12"), ("YC-0034", "F2-WARD-B", "TH-INSU", 30, "NORMAL", 40, "Insulin trước ăn"),
            ("YC-0035", "F2-RESP", "TH-SALB", 15, "NORMAL", null, "Thuốc khí dung"), ("YC-0036", "F2-PEDS", "TH-PARA", 45, "NORMAL", null, "Hạ sốt"),
            ("YC-0037", "F2-ICU", "TH-NACL", 12, "NORMAL", null, "Dịch truyền"), ("YC-0038", "F2-WARD-A", "TH-AMOX", 20, "NORMAL", null, "Theo y lệnh"),
            ("YC-0032", "F2-SURG", "VT-TBANG", 25, "NORMAL", null, "Thay băng sau mổ"), ("YC-0038", "F2-WARD-A", "VT-GAC", 60, "NORMAL", null, ""),
            ("YC-0036", "F2-PEDS", "VT-GANG-S", 10, "NORMAL", null, ""), ("YC-0031", "F2-ICU", "VT-GANG-M", 12, "NORMAL", null, ""),
            ("YC-0039", "F2-WARD-Z", "TH-PARA", 10, "NORMAL", null, "Gõ sai mã khoa"), ("YC-0040", "F2-CARD", "MAY-THO", 1, "NORMAL", null, "Máy thở (thiết bị lớn)")
        ]),
        ("FILE-2", 7, "Phòng lấy mẫu", "mau-xet-nghiem-9h19.xlsx",
        [
            ("YC-0041", "F2-LAB", "XN-KHIMAU", 2, "URGENT", null, "BS trực ICU yêu cầu: khí máu động mạch"), ("YC-0042", "F2-LAB", "XN-MAU", 55, "NORMAL", null, "Mẫu sinh hoá các khoa")
        ]),
        ("FILE-3", 14, "Khoa Dược & Kho vật tư", "yeu-cau-tang-3.xlsx",
        [
            ("YC-0043", "F3-SURG-A", "TH-CEFT", 20, "URGENT", null, "BS phẫu thuật yêu cầu: kháng sinh trước ca mổ gấp"), ("YC-0044", "F3-OBS", "TH-NACL", 10, "NORMAL", null, "Dịch truyền"),
            ("YC-0045", "F3-ENT", "TH-SALB", 6, "NORMAL", null, ""), ("YC-0046", "F3-RECOV", "TH-PARA", 30, "NORMAL", 25, "Giảm đau sau mổ"),
            ("YC-0047", "F3-OR", "VT-TBANG", 12, "NORMAL", null, "Bộ dụng cụ phẫu thuật")
        ])
    ];

    // Layout accepted by the current ExcelImportParser (header on row 4, _RMMS with two keys).
    internal static byte[] Workbook((string Request, string Dest, string Item, int Qty, string Priority, int? Deadline, string Note)[] rows, DateTime receivedUtc)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("YeuCau");
        string[] headers = ["MaYeuCau", "Khoa", "MaHang", "SoLuong", "UuTien", "HanGiao", "GhiChu"];
        for (var i = 0; i < headers.Length; i++) sheet.Cell(4, i + 1).Value = headers[i];
        for (var i = 0; i < rows.Length; i++)
        {
            var (request, dest, item, qty, priority, deadline, note) = rows[i];
            string[] values = [request, dest, item, qty.ToString(), priority, deadline is { } m ? (receivedUtc + Vietnam).AddMinutes(m).ToString("HH:mm") : "", note];
            for (var c = 0; c < values.Length; c++) sheet.Cell(i + 5, c + 1).SetValue(values[c]);
        }
        workbook.Worksheets.Add("DanhMuc");
        var meta = workbook.Worksheets.Add("_RMMS");
        meta.Cell(1, 1).Value = "templateVersion"; meta.Cell(1, 2).Value = "RMMS-YC v4";
        meta.Cell(2, 1).Value = "maxRows"; meta.Cell(2, 2).Value = 600;
        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message + " Transaction rolled back.");
    }
}
