using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Plans.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Compatibility projections for the existing dispatch, trips and incidents React screens.</summary>
public static class FrontendOperationsContracts
{
    /// <summary>planDto of the mock. Battery and robot state come from the live robots of the floor.</summary>
    public static object ToFrontendPlan(this PlanDetailResponse plan, IReadOnlyDictionary<string, FrontendRobot> robots)
    {
        var tasks = plan.Tasks.Where(task => task.Status == "ASSIGNED").ToList();
        return new
        {
            createdAt = Clock(plan.CreatedAt), auto = (plan.Reason ?? string.Empty).StartsWith("Tự", StringComparison.Ordinal), why = plan.Reason ?? string.Empty,
            source = plan.Source, adjust = plan.ManualEditCount, tasksCount = plan.AssignedTaskCount, lateCount = plan.EstimatedLateTaskCount,
            baseLateCount = plan.BaselineLateTaskCount, late = Math.Round(plan.LateMinutes ?? 0, 1), baseLate = Math.Round(plan.BaselineLateMinutes ?? 0, 1),
            distance = Math.Round(plan.EstimatedDistanceM ?? 0), baseDistance = Math.Round(plan.BaselineDistanceM ?? 0), finish = Clock(plan.FinishAt),
            stopSeconds = plan.StopSeconds,
            trips = plan.Trips.Select(trip => new
            {
                robotId = trip.RobotCode, robotType = trip.RobotType, color = FrontendRobotMapper.Color(trip.RobotType), floor = plan.Floor,
                battery = robots.TryGetValue(trip.RobotCode, out var robot) ? robot.Battery : trip.Battery, slots = trip.Slots,
                weightKg = Math.Round(trip.WeightKg, 2), payloadKg = trip.PayloadKg ?? 0, distance = Math.Round(trip.EstimatedDistanceM ?? 0),
                back = Clock(trip.EstimatedEndAt), pickupName = trip.PickupName ?? trip.PickupLocation ?? string.Empty, homeName = trip.HomeName ?? string.Empty,
                moveTargets = trip.MoveTargets,
                tasks = tasks.Where(task => task.RobotCode == trip.RobotCode).Select(PlanTask).ToList()
            }).ToList(),
            waiting = plan.Tasks.Where(task => task.Status == "WAITING").Select(task => new
            {
                id = task.MissionCode, departmentName = task.DepartmentName ?? string.Empty, priority = task.Priority, note = Note(task),
                itemText = ItemText(task.ItemName, task.Quantity, task.Unit), weightKg = task.WeightKg, deadline = ClockOrNull(task.DeadlineAt),
                eta = Clock(task.EstimatedDeliveryAt), due = Due(task.Due), targets = task.Targets
            }).ToList(),
            lateRows = plan.Tasks.Where(task => task.LateReason is not null).OrderBy(task => task.MissionCode, StringComparer.Ordinal).Select(task => new
            {
                id = task.MissionCode, departmentName = task.DepartmentName ?? string.Empty, priority = task.Priority, deadline = ClockOrNull(task.DeadlineAt),
                eta = Clock(task.EstimatedDeliveryAt), lateMinutes = task.LateMinutes ?? 0, why = task.LateReason
            }).ToList(),
            busy = plan.Busy.Select(busy =>
            {
                var live = robots.GetValueOrDefault(busy.RobotCode);
                return new
                {
                    id = busy.RobotCode, type = busy.RobotType, color = FrontendRobotMapper.Color(busy.RobotType), stateLabel = live?.StateLabel ?? string.Empty,
                    stateTone = live?.StateTone ?? "muted", availableAt = ClockOrNull(busy.AvailableAt)
                };
            }).ToList()
        };
    }

    public static object ToFrontendPlanHistory(this PagedResponse<PlanSummaryResponse> plans) => new { items = plans.Items.Select(ToFrontendBatch).ToList() };

    /// <summary>batchDto of the mock: one released plan.</summary>
    public static object ToFrontendBatch(this PlanSummaryResponse plan) => new
    {
        id = plan.PlanCode, time = Clock(plan.ReleasedAt ?? plan.CreatedAt), by = plan.ReleasedBy ?? string.Empty, source = plan.Source,
        adjust = plan.ManualEditCount, trips = plan.TripCount, tasks = plan.AssignedTaskCount,
        distance = Math.Round(plan.EstimatedDistanceM ?? 0), baseDistance = Math.Round(plan.BaselineDistanceM ?? 0), result = plan.Result ?? string.Empty
    };

    /// <summary>GET /trips of the mock (trips.js): running trips with stops and compartments, and the last finished ones.</summary>
    public static object ToFrontendTrips(this TripBoardResponse board, IReadOnlyDictionary<string, FrontendRobot> robots, int lowBattery) => new
    {
        active = board.Active.Where(trip => robots.ContainsKey(trip.RobotCode)).Select(trip => ToFrontendTrip(trip, robots[trip.RobotCode])).ToList(),
        finished = board.Finished.Select(trip => new
        {
            id = trip.TripCode, robotId = trip.RobotCode, kindName = KindName(trip.Kind), start = ClockOrNull(trip.StartedAt), end = ClockOrNull(trip.CompletedAt),
            stops = trip.StopCount, status = trip.Status == "COMPLETED" ? "COMPLETED" : "ABORTED"
        }).ToList(),
        lowBattery
    };

    private static object ToFrontendTrip(TripBoardItemResponse trip, FrontendRobot robot)
    {
        var current = trip.Stops.TakeWhile(stop => stop.Done).Count();
        var moving = robot.IsConnected && robot.DisplayState is "moving" or "stopped";
        var missions = trip.Missions.ToDictionary(mission => mission.MissionCode);
        var slots = trip.Missions.Count > 0 && trip.Slots > 0
            ? Enumerable.Range(1, trip.Slots).Select(slot =>
            {
                var mission = trip.Missions.FirstOrDefault(value => value.SlotNo == slot);
                var loaded = mission is not null && trip.PickedUp && mission.Onboard;
                return new
                {
                    slot, state = !loaded ? "EMPTY" : mission!.Status == "DELIVERY_FAILED" ? "FAILED_ONBOARD" : "LOADED",
                    title = mission is null ? $"Ngăn {slot}: không dùng" : $"Ngăn {slot}: {mission.MissionCode} · {ItemText(mission.ItemName, mission.Quantity, mission.Unit)} · {(loaded ? "có hàng" : "trống")}"
                };
            }).ToList()
            : null;
        return new
        {
            id = trip.TripCode, kind = trip.Kind, kindName = KindName(trip.Kind), replacesBrokenRobot = trip.Kind == "REASSIGN", robot, slots,
            sensorText = slots is null ? null : trip.PickedUp ? $"cảm biến: {trip.OnboardKg.ToString("0.##", Vietnamese)} kg" : "chưa nạp hàng",
            stops = trip.Stops.Select((stop, index) =>
            {
                var kind = StopKind(stop.Action);
                var isCurrent = index == current;
                var now = string.Empty;
                if (stop.Done) now = ClockOrNull(stop.DoneAt) ?? "xong";
                else if (isCurrent && robot.DisplayState == "stopped")
                    now = kind switch
                    {
                        "drop" when robot.Await is { } wait => $"Chờ khoa lấy hàng · còn {wait.SecondsLeft / 60}:{wait.SecondsLeft % 60:00}",
                        "pickup" => "Đang xếp hàng",
                        "return" => "Đang dỡ hàng",
                        _ => "Đang dừng"
                    };
                else if (index >= current && moving)
                    now = stop.EstimatedAt is { } eta ? (isCurrent ? "Đang tới · " : string.Empty) + "~" + Clock(eta) : isCurrent ? "Đang tới" : string.Empty;
                return new
                {
                    seq = stop.Sequence, kind, label = StopLabel(kind, trip.Kind), locationName = stop.LocationName, done = stop.Done, current = isCurrent,
                    slotsCount = kind == "pickup" ? trip.Missions.Count : (int?)null,
                    tasks = kind == "pickup" ? [] : stop.MissionCodes.Select(code => missions.TryGetValue(code, out var mission)
                        ? $"{code} · {ItemText(mission.ItemName, mission.Quantity, mission.Unit)} · {FrontendTaskContractMapper.Status(mission.Status).Label.ToLowerInvariant()}" : code).ToList(),
                    now, showRobotState = isCurrent && now.Length == 0
                };
            }).ToList()
        };
    }

    private static object PlanTask(PlanTaskResponse task) => new
    {
        id = task.MissionCode, departmentName = task.DepartmentName ?? string.Empty, priority = task.Priority, note = Note(task),
        itemText = ItemText(task.ItemName, task.Quantity, task.Unit), weightKg = task.WeightKg, deadline = ClockOrNull(task.DeadlineAt),
        eta = Clock(task.EstimatedDeliveryAt), due = Due(task.Due)
    };

    // note of taskDto: item and quantity, then the note of the Operator.
    private static string Note(PlanTaskResponse task)
    {
        var item = ItemText(task.ItemName, task.Quantity, task.Unit);
        var note = task.Note ?? string.Empty;
        return item.Length == 0 ? note : note.Length > 0 ? $"{item} · {note}" : item;
    }

    private static object? Due(PlanDueResponse? due) => due is null ? null : new { late = due.Late, minutes = due.Minutes };
    // tItem() of engine.js.
    private static string ItemText(string? name, int? quantity, string? unit) => name is null ? string.Empty : $"{name} × {quantity} {unit}".Trim();
    private static string StopKind(string action) => action switch { "PICKUP" => "pickup", "DROP" => "drop", "RETURN" => "return", _ => "visit" };
    private static string StopLabel(string kind, string tripKind) => kind switch
    {
        "pickup" => "Lấy hàng", "drop" => "Giao", "return" => "Mang hàng về", _ => tripKind is "WASTE" or "CLEAN" ? KindName(tripKind) : "Đi qua"
    };
    // TKIND of engine.js.
    private static string KindName(string kind) => kind switch
    {
        "DELIVERY" => "Giao hàng", "REASSIGN" => "Giao lại (thay robot)", "WASTE" => "Gom rác", "CLEAN" => "Lau hành lang", _ => kind
    };

    public static object ToFrontendIncidents(this PagedResponse<IncidentListItemResponse> page, string? requestedFilter) => new
    {
        filter = string.Equals(requestedFilter, "open", StringComparison.OrdinalIgnoreCase) ? "open" : "all",
        filters = new[] { new { key = "all", label = "Tất cả", count = page.Total }, new { key = "open", label = "Đang mở", count = page.Items.Count(item => item.Status != "RESOLVED") } },
        items = page.Items.Select(ToFrontendIncidentListItem).ToList(),
        stats = new { open = page.Items.Count(item => item.Status != "RESOLVED"), oldestOpenSeconds = 0L, resolved = page.Items.Count(item => item.Status == "RESOLVED"), byOperator = 0, auto = 0, avgOperatorSeconds = (long?)null, deliveredByHuman = 0, total = page.Total },
        defaultId = page.Items.FirstOrDefault(item => item.Status != "RESOLVED")?.Id.ToString("D")
    };

    public static object ToFrontendIncident(this IncidentDetailResponse incident) => new
    {
        id = incident.Id.ToString("D"), typeName = incident.Type, selfFailed = false,
        status = incident.Status, severity = Severity(incident.Severity), phase = Phase(incident.Phase),
        doc = new { code = incident.ScenarioCode ?? incident.Type, tone = "muted", label = incident.Category, note = string.Empty },
        robotLabel = incident.RobotCode, detectedAt = Clock(incident.CreatedAt), openSeconds = (long?)null,
        resolvedAfterSeconds = (long?)null, disconnectTimeout = (int?)null, cargoNote = (object?)null,
        remaining = incident.Missions.Select(mission => new { id = mission.MissionCode, departmentName = "—", priority = "NORMAL" }).ToList(),
        stopsLeft = Array.Empty<string>(), resolution = incident.Status == "RESOLVED" ? new { text = incident.ResolutionNote ?? "Đã xử lý", by = incident.ResolvedBy ?? "Hệ thống" } : null,
        self = (object?)null,
        human = (object?)null,
        decision = new
        {
            proposal = new { action = incident.SuggestedAction ?? "ACCEPT", label = incident.SuggestedAction ?? "Chờ Operator xử lý", target = (object?)null, note = (string?)null },
            why = incident.Message,
            options = incident.AllowedActions.Where(action => action != "ACCEPT").Select(action => new { action, label = action, disabled = false, disabledReason = (string?)null }).ToList(),
            operators = Array.Empty<object>(), humanTask = "xử lý sự cố"
        },
        timeline = incident.Timeline.Select(entry => new { time = Clock(entry.OccurredAt), text = entry.Note ?? entry.EventType, who = entry.Actor }).ToList()
    };

    private static object ToFrontendIncidentListItem(IncidentListItemResponse incident) => new
    {
        id = incident.Id.ToString("D"), robotId = incident.RobotCode ?? "Hệ thống", categoryName = incident.Category,
        typeName = incident.Type, time = Clock(incident.CreatedAt), status = incident.Status,
        severity = Severity(incident.Severity), phase = Phase(incident.Phase),
        doc = new { code = incident.ScenarioCode ?? incident.Type }
    };
    private static object Severity(string value) => new { label = value, tone = value == "CRITICAL" ? "crit" : value == "WARNING" ? "warn" : "accent" };
    private static object Phase(string? value) => new { label = value ?? "Chờ Operator", tone = value == "HUMAN" ? "accent" : value == "SELF" ? "warn" : "crit" };
    private static readonly System.Globalization.CultureInfo Vietnamese = System.Globalization.CultureInfo.GetCultureInfo("vi-VN");
    private static string Clock(DateTimeOffset? value) => ClockOrNull(value) ?? "—";
    private static string? ClockOrNull(DateTimeOffset? value) => value is { } at ? VietnamTime.Clock(at.UtcDateTime) : null;
}
