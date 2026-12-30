using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Robots.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>GET /robots for the Administrator: retired robots of S.retired come along (SC-05).</summary>
public sealed record FrontendRobotsAdminResponse(IReadOnlyList<FrontendRobot> Robots, IReadOnlyList<object> Humans, IReadOnlyList<FrontendRetiredRobot> Retired,
    IReadOnlyList<string> Fresh);
public sealed record FrontendRetiredRobot(string Id, string Type, string Floor, string RetiredAt, string By);
public sealed record FrontendRobotCreated(FrontendRobot Robot);
public sealed record FrontendRobotUpdated(FrontendRobot Robot, bool Changed);
public sealed record FrontendRobotSuspended(FrontendRobot Robot, bool Pending);
public sealed record FrontendRobotTypeUpdated(FrontendRobotType Type, bool Changed);

/// <summary>robotDetailDto of the mock: what SC-14 shows of one robot.</summary>
public sealed record FrontendRobotDetail(FrontendRobot Robot, string TypeName, int TypeSlots, decimal? SlotKg, string? SlotDim, double Speed,
    int? LastSeenSeconds, int Timeout, FrontendRobotStation? ChargingAt, int LoadedSlots, IReadOnlyList<FrontendRobotSlot> SlotRows,
    FrontendRobotTrip? Trip, IReadOnlyList<FrontendRobotEvent> Events, FrontendRobotToday? Today, IReadOnlyList<string> Blockers);
public sealed record FrontendRobotStation(string Code, string Name, int Used, int Ports);
public sealed record FrontendRobotSlot(int Slot, string? TaskId, string? Item, string? Dest, string? Sensor, IReadOnlyList<FrontendRobotChip> Chips);
public sealed record FrontendRobotChip(string Text, string Tone, bool Plain = false, string? Title = null);
public sealed record FrontendRobotTrip(string Id, string KindName, string? Start, IReadOnlyList<FrontendRobotTripStop> Stops);
public sealed record FrontendRobotTripStop(string Kind, string Name, IReadOnlyList<string> TaskIds, bool Done, string? DoneAt, bool Current);
public sealed record FrontendRobotEvent(string T, string Act, string Obj);
public sealed record FrontendRobotToday(int? Score, int Done, int ByHuman, int Failed, double? Ontime, int DlN, int LateN, int Incidents, int IncidentsOpen);

public static class FrontendRobotAdminMapper
{
    public static FrontendRetiredRobot ToFrontend(this RetiredRobotResponse robot, DateTime now) =>
        new(robot.Code, robot.Type, robot.Floor, VietnamTime.When(robot.RetiredAt, now), robot.By ?? "—");

    public static FrontendRobotDetail ToFrontendRobotDetail(this RobotOverviewResponse overview, FrontendRobot robot, TripBoardItemResponse? trip,
        RobotLiveView? live, int timeout, DateTime now)
    {
        var slots = overview.TypeSlots > 0 ? SlotRows(robot, trip) : [];
        var lastSeen = live?.State is null ? robot.ReceivedAt : live.LastSeenAt;
        return new FrontendRobotDetail(robot, overview.TypeName, overview.TypeSlots, overview.SlotKg, overview.SlotDim, live?.State?.Speed ?? 0,
            lastSeen is { } at ? (int)Math.Max(0, Math.Round((now - at).TotalSeconds)) : null, timeout,
            overview.ChargingAt is { } station ? new FrontendRobotStation(station.Code, station.Name, station.Used, station.Ports) : null,
            slots.Count(slot => slot.Sensor == "Còn hàng"), slots, trip is null ? null : Trip(trip),
            overview.Events.Select(item => Event(item, overview.Code, now)).ToList(),
            overview.Today is { } today ? new FrontendRobotToday(today.Score, today.Done, today.ByHuman, today.Failed, today.OnTime, today.DeadlineCount, today.LateCount,
                today.Incidents, today.IncidentsOpen) : null, overview.Blockers);
    }

    // SlotsCard of RobotDetailPage: one row per slot, the sensor and the chips of the task in it.
    private static List<FrontendRobotSlot> SlotRows(FrontendRobot robot, TripBoardItemResponse? trip)
    {
        var delivery = trip is { Kind: "DELIVERY" or "REASSIGN" };
        var cells = robot.Await?.Cells ?? [];
        var destinations = trip?.Stops.SelectMany(stop => stop.MissionCodes.Select(code => (code, stop.LocationName)))
            .GroupBy(value => value.code).ToDictionary(group => group.Key, group => group.Last().LocationName) ?? [];
        return Enumerable.Range(1, robot.Slots).Select(slot =>
        {
            var mission = delivery ? trip!.Missions.FirstOrDefault(value => value.SlotNo == slot) : null;
            if (mission is null) return new FrontendRobotSlot(slot, null, null, null, null, []);
            var loaded = trip!.PickedUp;
            var cell = cells.FirstOrDefault(value => value.TaskId == mission.MissionCode);
            bool? has = !loaded ? null : cell is not null ? !cell.Empty : mission.Onboard;
            var chips = cell is not null
                ? [cell.Empty ? new FrontendRobotChip("Đã lấy, ngăn trống", "ok") : new FrontendRobotChip("Ngăn mở, chờ khoa lấy", "warn")]
                : !loaded ? [new FrontendRobotChip("Chưa nạp hàng", "muted")] : TaskChips(mission);
            return new FrontendRobotSlot(slot, mission.MissionCode, FrontendOperationsContracts.ItemText(mission.ItemName, mission.Quantity, mission.Unit),
                destinations.GetValueOrDefault(mission.MissionCode), has is null ? "—" : has.Value ? "Còn hàng" : "Trống", chips);
        }).ToList();
    }

    // TaskChips of SimUi: the status of mst() and "hàng còn trên robot" for a failed delivery still on board.
    private static List<FrontendRobotChip> TaskChips(TripBoardMissionResponse mission)
    {
        var (label, tone) = FrontendTaskContractMapper.Status(mission.Status);
        var chips = new List<FrontendRobotChip> { new(label, tone, false, mission.Status) };
        if (mission.Status == "DELIVERY_FAILED" && mission.Onboard) chips.Add(new FrontendRobotChip("hàng còn trên robot", "warn", true));
        return chips;
    }

    private static FrontendRobotTrip Trip(TripBoardItemResponse trip)
    {
        var current = trip.Stops.TakeWhile(stop => stop.Done).Count();
        return new FrontendRobotTrip(trip.TripCode, trip.Kind switch { "WASTE" => "Gom rác", "CLEAN" => "Lau hành lang", _ => "Giao hàng" },
            trip.StartedAt is { } start ? VietnamTime.Clock(start.UtcDateTime) : null,
            trip.Stops.Select((stop, index) => new FrontendRobotTripStop(FrontendOperationsContracts.StopKind(stop.Action), stop.LocationName,
                stop.MissionCodes, stop.Done, stop.DoneAt is { } at ? VietnamTime.Clock(at.UtcDateTime) : null, index == current)).ToList());
    }

    // log() of engine.js: the same words for the actions of SC-05 and SC-14.
    private static FrontendRobotEvent Event(RobotEventResponse item, string code, DateTime now)
    {
        var target = item.Target.StartsWith($"Robot:{code}", StringComparison.Ordinal) ? item.Target[6..].Replace(";", " · ") : code;
        var act = item.Text ?? item.Action switch
        {
            "ROBOT_CREATED" => "Đăng ký robot", "ROBOT_UPDATED" => "Sửa robot", "ROBOT_SUSPENDED" => "Tạm ngưng robot",
            "ROBOT_SUSPEND_REQUESTED" => "Hẹn tạm ngưng robot", "ROBOT_RESUMED" => "Kích hoạt lại robot", "ROBOT_MAINTENANCE_ENTERED" => "Gửi bảo trì",
            "ROBOT_BACK_IN_SERVICE" => "Đưa về hoạt động", "ROBOT_DECOMMISSIONED" => "Ngừng dùng robot", "ROBOT_RESTORED" => "Dùng lại robot", "CHARGING_SESSION_QUEUED" => "Gửi đi sạc",
            "CHARGING_SESSION_STARTED" => "Bắt đầu sạc", "CHARGING_SESSION_COMPLETED" => "Sạc xong", "CHARGING_SESSION_INTERRUPTED" => "Ngừng sạc",
            _ => item.Action
        };
        return new FrontendRobotEvent(VietnamTime.When(item.At, now), act, target);
    }

    /// <summary>GET /robots/{id}/history: trips, incidents and charging sessions by public code.</summary>
    public static object ToFrontendHistory(this RobotHistoryResponse history) => new
    {
        trips = history.Trips.Select(trip => new
        {
            id = trip.TripCode, status = trip.Status, tasks = trip.MissionCount, createdAt = trip.CreatedAt, startedAt = trip.StartedAt, completedAt = trip.CompletedAt
        }).ToList(),
        incidents = history.Alerts.Select(alert => new
        {
            type = alert.AlertType, severity = alert.Severity, status = alert.Status, message = alert.Message, createdAt = alert.CreatedAt, resolvedAt = alert.ResolvedAt
        }).ToList(),
        charges = history.ChargingSessions.Select(session => new
        {
            station = session.StationLocationCode, stationName = session.StationName, queuedAt = session.QueuedAt, startedAt = session.StartedAt,
            endedAt = session.EndedAt, minutes = session.DurationMinutes is { } minutes ? Math.Round(minutes, 1) : (double?)null
        }).ToList()
    };
}
