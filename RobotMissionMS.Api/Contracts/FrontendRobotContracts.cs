using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Locations.DTOs;
using RobotMissionMS.Business.Features.Robots.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>
/// Map coordinates of the frontend: 10 px = 1 m, origin at the top left, y downwards. Robots and the database use metres with
/// y to the north, so y is mirrored at the map height. The scale is fixed: a map may be wider than the 1000 px frame (F2 is 102 m).
/// </summary>
public static class FrontendMapScale
{
    public const double PixelsPerMeter = 10;
    public const double ViewWidth = 1000;
    public const double ViewHeight = 440;
    public const double DefaultHeightM = ViewHeight / PixelsPerMeter;

    public static double X(double meters) => Math.Round(meters * PixelsPerMeter, 1);
    public static double Y(double meters, double mapHeightM) => Math.Round((mapHeightM - meters) * PixelsPerMeter, 1);

    public static FrontendRoom? Room(LocationResponse location, double mapHeightM) =>
        location is { RectX: { } x, RectY: { } y, RectW: { } w, RectH: { } h }
            ? new FrontendRoom(X(x), Y(y + h, mapHeightM), X(w), X(h)) : null;
}

/// <summary>Combines the database row with the latest telemetry (docs/06 decision 3), following robotDto of the mock.</summary>
public static class FrontendRobotMapper
{
    public static FrontendRobot ToFrontendRobot(this RobotListItemResponse robot, RobotLiveView? live, RobotLiveCatalog catalog)
    {
        // Until the robot confirmed INIT its battery and status are start-up defaults.
        var reported = live?.State;
        var synced = reported is { IsSynced: true } ? reported : null;
        var connected = live?.IsConnected ?? robot.IsConnected;
        var height = catalog.MapHeights.TryGetValue(robot.Floor, out var value) ? value : FrontendMapScale.DefaultHeightM;
        var battery = synced?.Battery ?? robot.Battery;
        var state = DisplayState(robot, synced, live?.Charged == true);
        var display = connected || state == "waiting" ? state : "offline";
        // Emergency stop pressed by a person: only RESUME ends it. A robot stopped by an incident is ERROR in the database and goes on from there.
        var operatorStopped = display == "fault" && synced?.Error == "OPERATOR_STOP" && robot.State != "ERROR" && (robot.IncidentPhase != "SELF" || synced.StoppedByPerson);
        var (label, tone) = operatorStopped ? ("Dừng khẩn", "crit") : StatePresentation(display);
        var waiting = connected ? Await(synced, catalog) : null;
        return new FrontendRobot(robot.RobotCode, robot.Type, robot.TypeName, Color(robot.Type), robot.Floor,
            robot.HomeCode ?? string.Empty, robot.HomeName ?? string.Empty, robot.Slots, battery, battery < catalog.LowBatteryPercent,
            FrontendMapScale.X(reported?.X ?? robot.CurrentX ?? 0), FrontendMapScale.Y(reported?.Y ?? robot.CurrentY ?? 0, height),
            Status(state, robot), connected, display, label, tone,
            robot.SuspendRequested || state == "suspended", display == "charging" ? robot.HomeCode : null, false,
            robot.ActiveTripCode, Activity(robot, synced, display, waiting, catalog), waiting,
            FrontendIncidentMapper.ToFrontendRobotIncident(robot.IncidentCode, robot.IncidentType, robot.IncidentPhase), null,
            synced?.NextNodeId, synced?.AtStopSeq, live?.State is null ? robot.LastHeartbeatAt : live.LastSeenAt, robot.Note, operatorStopped);
    }

    /// <summary>MAINTENANCE and INACTIVE are decisions of people and only known to the database; the rest is what the robot does now.</summary>
    private static string DisplayState(RobotListItemResponse robot, RobotStateMessage? reported, bool charged)
    {
        if (robot.State == "MAINTENANCE") return "maintenance";
        if (robot.AwaitingFirstConnection) return "waiting";
        if (robot.State == "INACTIVE") return "suspended";
        return reported?.Status switch
        {
            // Sent to charge and not on its way yet: like rCharge of engine.js the robot shows "Về trạm" at once.
            // Once it has reported CHARGING, IDLE means the charge ended before the database caught up.
            "IDLE" when robot.State == "CHARGING" && robot.ActiveTripCode is null && !charged => "returning",
            "IDLE" => "idle",
            "MOVING" => "moving",
            "AT_STOP" => "stopped",
            "RETURNING" => "returning",
            "CHARGING" => "charging",
            "ERROR" => "fault",
            _ => robot.State switch { "ON_TRIP" => "moving", "CHARGING" => "charging", "ERROR" => "fault", _ => "idle" }
        };
    }

    // DBRS() of engine.js. A robot that stands still although the database has a trip for it is not free.
    private static string Status(string display, RobotListItemResponse robot) => display switch
    {
        "fault" => "ERROR",
        "maintenance" => "MAINTENANCE",
        "charging" => "CHARGING",
        "suspended" or "waiting" => "INACTIVE",
        "moving" or "stopped" => "ON_TRIP",
        _ => robot.ActiveTripCode is null ? "AVAILABLE" : "ON_TRIP"
    };

    private static FrontendAwait? Await(RobotStateMessage? state, RobotLiveCatalog catalog)
    {
        if (state is not { Status: "AT_STOP", Wait: { Expect: "UNLOAD", Phase: not "CLOSING" } wait }) return null;
        var slots = wait.Slots ?? [];
        var cells = (state.Compartments ?? []).Where(cell => slots.Contains(cell.Slot))
            .Select(cell => new FrontendAwaitCell(cell.Slot, cell.TaskId, !cell.Occupied)).ToList();
        var left = Math.Max(0, wait.LeftSec);
        return new FrontendAwait(state.AtNodeId ?? string.Empty, Name(state.AtNodeId, catalog), left,
            Math.Max(1, Math.Max(left, wait.TimeoutSec ?? left)), cells);
    }

    private static string Activity(RobotListItemResponse robot, RobotStateMessage? state, string display, FrontendAwait? waiting, RobotLiveCatalog catalog)
    {
        var home = robot.HomeName ?? robot.HomeCode ?? string.Empty;
        var trip = robot.ActiveTripCode is { } code ? $" · {code}" : string.Empty;
        if (robot.IncidentCode is { } incident) return $"{incident} · {Business.Features.Incidents.IncidentRules.TypeName(robot.IncidentType ?? string.Empty)}";
        return display switch
        {
            "offline" => "Không nhận được trạng thái",
            _ when waiting is not null => $"Chờ khoa lấy hàng {waiting.SecondsLeft / 60}:{waiting.SecondsLeft % 60:00}",
            "charging" => $"Đang sạc tại {home}",
            // Where the trip goes next. The robot reports the next junction on its way, which may be in front of a room it only passes.
            "moving" => robot.NextStopName is { } stop ? $"Tới: {stop}{trip}" : $"Đang chạy{trip}",
            "stopped" when state?.AtNodeId is { } at => $"{(state.Wait?.Expect == "LOAD" ? "Chờ xếp hàng tại" : "Tại")}: {Name(at, catalog)}{trip}",
            "returning" => $"Về trạm: {home}{trip}",
            "fault" => state?.Error switch { "OPERATOR_STOP" => "Đứng yên, chờ cho chạy tiếp", "BATTERY_CRITICAL" => "Hết pin, chờ người tới", _ => "Robot báo lỗi" } + trip,
            "idle" when robot.ActiveTripCode is not null => $"Chuyến {robot.ActiveTripCode} chưa chạy trên robot",
            _ => home
        };
    }

    // J:F2-ICU is the corridor junction in front of F2-ICU.
    private static string Name(string? node, RobotLiveCatalog catalog)
    {
        if (string.IsNullOrEmpty(node)) return string.Empty;
        if (node == "HOME") return "trạm";
        var code = node.StartsWith("J:", StringComparison.Ordinal) ? node[2..] : node;
        return catalog.LocationNames.TryGetValue(code, out var name) ? name : code;
    }

    public static string Color(string type) => type switch
    {
        "MED_CART" => "var(--r-med)", "SUPPLY_CART" => "var(--r-sup)", "WASTE_CART" => "var(--r-waste)", "CLEAN_BOT" => "var(--r-clean)",
        _ => "var(--muted)"
    };

    // RSTATE of engine.js.
    private static (string Label, string Tone) StatePresentation(string state) => state switch
    {
        "idle" => ("Sẵn sàng", "ok"), "moving" => ("Đang chạy", "accent"), "stopped" => ("Dừng tại điểm", "accent"),
        "returning" => ("Về trạm", "accent"), "charging" => ("Đang sạc", "warn"), "fault" => ("Báo lỗi", "crit"),
        "maintenance" => ("Bảo trì", "muted"), "waiting" => ("Chờ kết nối", "warn"), "suspended" => ("Tạm ngưng", "pause"),
        _ => ("Mất kết nối", "crit")
    };
}
