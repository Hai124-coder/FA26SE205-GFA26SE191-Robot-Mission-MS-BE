using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Compatibility projections for the existing dispatch, trips and incidents React screens.</summary>
public static class FrontendOperationsContracts
{
    /// <summary>The dispatch screen. Battery and robot state come from the live robots of the floor.</summary>
    public static object ToFrontend(this DispatchBoardResponse board, IReadOnlyDictionary<string, FrontendRobot> robots, DateTime now) => new
    {
        floor = board.Floor, paused = board.PausedAt is not null, pausedBy = board.PausedBy, pausedAt = ClockOrNull(board.PausedAt), maintenance = board.Maintenance, source = board.Source,
        gatherSeconds = board.GatherSeconds, earlyMinutes = board.EarlyMinutes, lateMinutes = board.LateMinutes,
        robots = board.Robots.Select(robot =>
        {
            var live = robots.GetValueOrDefault(robot.Code);
            return new
            {
                id = robot.Code, type = robot.Type, color = FrontendRobotMapper.Color(robot.Type), state = robot.State, stateLabel = live?.StateLabel ?? string.Empty, stateTone = live?.StateTone ?? "muted",
                battery = live?.Battery, availableAt = robot.AvailableAt, availableText = ClockOrNull(robot.AvailableAt)
            };
        }).ToList(),
        next = board.Next.Select(trip => new
        {
            robotId = trip.RobotCode, robotType = trip.RobotType, color = FrontendRobotMapper.Color(trip.RobotType), battery = robots.GetValueOrDefault(trip.RobotCode)?.Battery, slots = trip.Slots,
            weightKg = Math.Round(trip.WeightKg, 2), payloadKg = trip.PayloadKg, ready = trip.Ready, leaveAt = trip.LeaveAt, leaveText = Clock(trip.LeaveAt), back = Clock(trip.BackAt), distance = trip.DistanceM,
            pickupName = trip.PickupName ?? string.Empty, homeName = trip.HomeName ?? string.Empty, tasks = trip.Missions.Select(mission => DispatchTask(mission, now)).ToList()
        }).ToList(),
        waiting = board.Waiting.Select(mission => DispatchTask(mission, now)).ToList()
    };

    private static object DispatchTask(DispatchMissionResponse mission, DateTime now) => new
    {
        id = mission.MissionCode, departmentName = mission.DepartmentName ?? string.Empty, priority = mission.Priority, itemText = ItemText(mission.ItemName, mission.Quantity, mission.Unit),
        weightKg = mission.WeightKg, note = mission.Note ?? string.Empty, waitedSeconds = (long)Math.Max(0, (now - mission.CreatedAt.UtcDateTime).TotalSeconds),
        deadline = ClockOrNull(mission.DeadlineAt), deadlineText = mission.DeadlineText, eta = ClockOrNull(mission.Eta), late = mission.Late, lateReason = mission.LateReason,
        robotId = mission.RobotCode, chosenRobot = mission.ChosenRobot, reason = mission.Reason, again = mission.Again, targets = mission.Targets
    };

    public static object ToFrontendPlanHistory(this PagedResponse<PlanSummaryResponse> plans) => new { items = plans.Items.Select(ToFrontendBatch).ToList() };

    /// <summary>batchDto of the mock: one robot that left. By: "" when the system sent it.</summary>
    public static object ToFrontendBatch(this PlanSummaryResponse plan) => new
    {
        id = plan.PlanCode, date = VietnamTime.Local((plan.ReleasedAt ?? plan.CreatedAt).UtcDateTime).ToString("dd'/'MM"), time = Clock(plan.ReleasedAt ?? plan.CreatedAt),
        by = plan.ReleasedBy ?? string.Empty, source = plan.Source, robots = plan.RobotCodes, adjust = plan.ManualEditCount, trips = plan.TripCount, tasks = plan.AssignedTaskCount,
        late = Math.Round(plan.LateMinutes ?? 0, 1), baseLate = Math.Round(plan.BaselineLateMinutes ?? 0, 1), avg = plan.AverageDeliverySec, baseAvg = plan.BaselineAverageDeliverySec,
        distance = Math.Round(plan.EstimatedDistanceM ?? 0), result = plan.Result ?? string.Empty
    };

    /// <summary>GET /trips of the mock (trips.js): running trips with stops and compartments, and the last finished ones.</summary>
    public static object ToFrontendTrips(this TripBoardResponse board, IReadOnlyDictionary<string, FrontendRobot> robots, int lowBattery, DateTime now) => new
    {
        active = board.Active.Where(trip => robots.ContainsKey(trip.RobotCode)).Select(trip => ToFrontendTrip(trip, robots[trip.RobotCode])).ToList(),
        finished = board.Finished.Select(trip => new
        {
            id = trip.TripCode, robotId = trip.RobotCode, kindName = KindName(trip.Kind), start = WhenOrNull(trip.StartedAt, now), end = WhenOrNull(trip.CompletedAt, now),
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
            // Worked out from the missions still on board: a compartment only knows whether it is empty.
            sensorText = slots is null ? null : !trip.PickedUp ? "chưa nạp hàng" : trip.OnboardKg > 0 ? $"còn hàng, khoảng {trip.OnboardKg.ToString("0.##", Vietnamese)} kg" : "không còn hàng",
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

    // tItem() of engine.js.
    internal static string ItemText(string? name, int? quantity, string? unit) => name is null ? string.Empty : $"{name} × {quantity} {unit}".Trim();
    internal static string StopKind(string action) => action switch { "PICKUP" => "pickup", "DROP" => "drop", "RETURN" => "return", _ => "visit" };
    private static string StopLabel(string kind, string tripKind) => kind switch
    {
        "pickup" => "Lấy hàng", "drop" => "Giao", "return" => "Mang hàng về", _ => tripKind is "WASTE" or "CLEAN" ? KindName(tripKind) : "Đi qua"
    };
    // TKIND of engine.js.
    private static string KindName(string kind) => kind switch
    {
        "DELIVERY" => "Giao hàng", "REASSIGN" => "Giao lại (thay robot)", "WASTE" => "Gom rác", "CLEAN" => "Lau hành lang", _ => kind
    };

    private static readonly System.Globalization.CultureInfo Vietnamese = System.Globalization.CultureInfo.GetCultureInfo("vi-VN");
    private static string Clock(DateTimeOffset? value) => ClockOrNull(value) ?? "—";
    private static string? WhenOrNull(DateTimeOffset? value, DateTime now) => value is { } at ? VietnamTime.When(at.UtcDateTime, now) : null;
    private static string? ClockOrNull(DateTimeOffset? value) => value is { } at ? VietnamTime.Clock(at.UtcDateTime) : null;
}
