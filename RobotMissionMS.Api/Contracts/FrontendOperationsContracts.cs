using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Plans.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Compatibility projections for the existing dispatch, trips and incidents React screens.</summary>
public static class FrontendOperationsContracts
{
    public static object ToFrontendPlan(this PlanDetailResponse plan) => new
    {
        createdAt = Clock(plan.CreatedAt), auto = false, why = plan.Reason ?? string.Empty, source = plan.Source,
        adjust = plan.ManualEditCount, tasksCount = plan.AssignedTaskCount, lateCount = plan.EstimatedLateTaskCount,
        baseLateCount = plan.EstimatedLateTaskCount, late = 0m, baseLate = 0m,
        distance = Math.Round(plan.EstimatedDistanceM ?? 0), baseDistance = Math.Round(plan.BaselineDistanceM ?? 0),
        finish = plan.Trips.Select(t => t.EstimatedEndAt).Where(t => t is not null).Max() is { } end ? Clock(end) : "—",
        stopSeconds = 0,
        trips = plan.Trips.Select(trip => new
        {
            robotId = trip.RobotCode, robotType = trip.RobotType, color = Color(trip.RobotType), floor = plan.Floor,
            battery = 0, slots = plan.Tasks.Count(task => task.RobotCode == trip.RobotCode), weightKg = 0m, payloadKg = 0m,
            distance = Math.Round(trip.EstimatedDistanceM ?? 0), back = Clock(trip.EstimatedEndAt),
            pickupName = trip.PickupLocation ?? "—", homeName = "—",
            moveTargets = plan.Trips.Where(candidate => candidate.RobotCode != trip.RobotCode).Select(candidate => candidate.RobotCode).ToList(),
            tasks = plan.Tasks.Where(task => task.RobotCode == trip.RobotCode).Select(task => new
            {
                id = task.MissionCode, departmentName = task.DepartmentName ?? "—", priority = task.Priority, note = string.Empty, itemText = string.Empty,
                weightKg = 0m, deadline = Clock(task.DeadlineAt), eta = Clock(task.EstimatedDeliveryAt), due = (object?)null
            }).ToList()
        }).ToList(),
        waiting = plan.Tasks.Where(task => task.RobotCode is null).Select(task => new
        {
            id = task.MissionCode, departmentName = task.DepartmentName ?? "—", priority = task.Priority, note = string.Empty,
            itemText = string.Empty, weightKg = 0m, deadline = Clock(task.DeadlineAt), eta = Clock(task.EstimatedDeliveryAt),
            due = (object?)null, targets = plan.Trips.Select(trip => trip.RobotCode).ToList()
        }).ToList(),
        lateRows = Array.Empty<object>(), busy = Array.Empty<object>()
    };

    public static object ToFrontendPlanHistory(this PagedResponse<PlanSummaryResponse> plans) => new
    {
        items = plans.Items.Select(plan => new
        {
            id = plan.Id.ToString("D"), time = Clock(plan.CreatedAt), by = string.Empty, source = plan.Source,
            adjust = plan.ManualEditCount, trips = plan.TripCount, tasks = plan.AssignedTaskCount,
            distance = Math.Round(plan.EstimatedDistanceM ?? 0), baseDistance = Math.Round(plan.BaselineDistanceM ?? 0), result = plan.Status
        }).ToList()
    };

    public static object ToFrontendTrips(this PagedResponse<TripListItemResponse> trips) => new
    {
        active = trips.Items.Where(trip => trip.Status is "DISPATCHED" or "IN_PROGRESS").Select(trip => new
        {
            id = trip.TripCode, kind = trip.Status, kindName = trip.Status, replacesBrokenRobot = false,
            robot = Robot(trip.RobotCode, trip.Floor), slots = (object?)null, sensorText = (string?)null,
            stops = Array.Empty<object>()
        }).ToList(),
        finished = trips.Items.Where(trip => trip.Status is "COMPLETED" or "ABORTED").Select(trip => new
        {
            id = trip.TripCode, robotId = trip.RobotCode, kindName = trip.Status, start = Clock(trip.StartedAt),
            end = Clock(trip.CompletedAt), stops = trip.TaskCount, status = trip.Status
        }).ToList(),
        lowBattery = 20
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
    private static object Robot(string id, string floor) => new { id, color = "#64748b", floor, battery = 0, lowBattery = false, isConnected = true, displayState = "moving", stateLabel = "Đang chạy", stateTone = "accent" };
    private static object Severity(string value) => new { label = value, tone = value == "CRITICAL" ? "crit" : value == "WARNING" ? "warn" : "accent" };
    private static object Phase(string? value) => new { label = value ?? "Chờ Operator", tone = value == "HUMAN" ? "accent" : value == "SELF" ? "warn" : "crit" };
    private static string Clock(DateTimeOffset? value) => value?.ToLocalTime().ToString("HH:mm") ?? "—";
    private static string Color(string type) => type == "MED_CART" ? "#2563eb" : type == "SUPPLY_CART" ? "#0ea5a4" : "#64748b";
}
