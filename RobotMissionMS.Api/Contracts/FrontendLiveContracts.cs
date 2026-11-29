using RobotMissionMS.Business.Features.Configuration.DTOs;
using RobotMissionMS.Business.Features.Floors.DTOs;
using RobotMissionMS.Business.Features.Items.DTOs;
using RobotMissionMS.Business.Features.Locations.DTOs;
using RobotMissionMS.Business.Features.MissionTypes.DTOs;
using RobotMissionMS.Business.Features.Robots.DTOs;

namespace RobotMissionMS.Api.Contracts;

// API-boundary projections consumed by the existing React live-map screens.
// Business DTOs keep database-oriented names and IDs; these preserve the mock contract.
public sealed record FrontendItemsResponse(IReadOnlyList<FrontendItem> Items, int MaxPerRow);
public sealed record FrontendItem(string Code, string Name, string MissionType, string Unit, string? Pack,
    decimal? Kg, int CapPerSlot, string? LimitedBy, decimal? FullSlotKg, int? SlotLoadPct);
public sealed record FrontendMissionTypesResponse(IReadOnlyList<FrontendMissionType> Items);
public sealed record FrontendMissionType(string Code, string Name, string Mode, string RobotType,
    bool Enabled, int? ConfirmTimeout, string? Description);
public sealed record FrontendRobotTypesResponse(IReadOnlyList<FrontendRobotType> Items);
public sealed record FrontendRobotType(string Code, string Name, string Color, int Slots, decimal? SlotKg,
    string? SlotSize, decimal? Payload, string PayloadUnit, decimal? Speed, string? Description);
public sealed record FrontendFloorsResponse(IReadOnlyList<FrontendFloor> Items);
public sealed record FrontendFloor(string Code, string Name, string ShortName, string? Description);
public sealed record FrontendLocationsResponse(IReadOnlyList<FrontendLocation> Items);
public sealed record FrontendLocation(string Code, string Name, string Floor, string FloorName, string Kind,
    string KindName, double? X, double? Y, object? Room, int? Ports);
public sealed record FrontendMapResponse(FrontendMapFloor Floor, double[] ViewBox, double CorridorY,
    IReadOnlyList<FrontendLocation> Locations);
public sealed record FrontendMapFloor(string Code, string Name);
public sealed record FrontendRobotsResponse(IReadOnlyList<FrontendRobot> Robots, IReadOnlyList<object> Humans);
public sealed record FrontendRobot(string Id, string Type, string TypeName, string Color, string Floor, string Home,
    string HomeName, int Slots, int Battery, bool LowBattery, double X, double Y, string Status, bool IsConnected,
    string DisplayState, string StateLabel, string StateTone, bool Suspended, string? Station, bool WaitingForPort,
    string? TripId, string Activity, object? Await, object? Incident, object? Route);
public sealed record FrontendConfig(int LowBat, int StopProd, int Heartbeat, int ScheduleMaxWait, decimal Beta,
    IReadOnlyDictionary<string, string> Priorities);

public static class FrontendLiveContractMapper
{
    public const double MapViewWidth = 1000;
    public const double MapViewHeight = 440;
    private static readonly IReadOnlyDictionary<string, string> PriorityLabels = new Dictionary<string, string>
    {
        ["NORMAL"] = "Thường", ["HIGH"] = "Cao", ["URGENT"] = "Khẩn"
    };

    public static FrontendItemsResponse ToFrontendItems(this IReadOnlyList<ItemResponse> items) => new(
        items.Where(item => item.IsActive).Select(item => new FrontendItem(item.Code, item.Name, item.MissionType,
            item.Unit, item.Packaging, item.KgPerUnit, item.MaxQtyPerSlot, item.CapacityLimitReason,
            item.KgPerUnit is { } kg ? kg * item.MaxQtyPerSlot : null,
            item.MaxLoadPerSlotKg is > 0 && item.KgPerUnit is { } load
                ? (int)Math.Round(load * item.MaxQtyPerSlot / item.MaxLoadPerSlotKg.Value * 100m) : null)).ToList(), 600);

    public static FrontendMissionTypesResponse ToFrontendMissionTypes(this IReadOnlyList<MissionTypeResponse> types) => new(
        types.Select(type => new FrontendMissionType(type.Code, type.Name, type.Mode, type.RobotType, type.IsActive,
            type.WaitTimeoutSeconds == 0 ? null : type.WaitTimeoutSeconds, type.PickupKind)).ToList());

    public static FrontendRobotTypesResponse ToFrontendRobotTypes(this IReadOnlyList<RobotTypeResponse> types) => new(
        types.Select(type => new FrontendRobotType(type.TypeCode, type.Name, type.ColorHex, type.Slots,
            type.MaxLoadPerSlotKg, SlotSize(type), type.MaxPayloadKg, "kg", type.SpeedMs, type.Description)).ToList());

    public static FrontendFloorsResponse ToFrontendFloors(this IReadOnlyList<FloorResponse> floors) => new(
        floors.Where(floor => floor.IsActive).Select(floor => new FrontendFloor(floor.Code, floor.Name, floor.Code, floor.Description)).ToList());

    public static FrontendLocation ToFrontendLocation(this LocationResponse location, double? x = null, double? y = null,
        int? ports = null) => new(location.Code, location.Name, location.Floor, location.FloorName, location.Kind,
            LocationKindName(location.Kind), x, y, null, ports);

    public static FrontendConfig ToFrontendConfig(this ConfigurationResponse config) => new(config.WarningBatteryPercent,
        config.PickupLoadingSeconds, config.HeartbeatTimeoutSeconds, config.ScheduleMaxWaitMinutes,
        config.SchedulerDistanceBeta, PriorityLabels);

    public static FrontendRobot ToFrontendRobot(this RobotListItemResponse robot)
        => robot.ToFrontendRobot(MapViewWidth, MapViewHeight);

    public static FrontendRobot ToFrontendRobot(this RobotListItemResponse robot, double mapWidthMeters, double mapHeightMeters)
    {
        var display = DisplayState(robot.State, robot.IsConnected);
        var (label, tone) = StatePresentation(display);
        return new FrontendRobot(robot.RobotCode, robot.Type, robot.TypeName, Color(robot.Type), robot.Floor,
            string.Empty, string.Empty, 0, robot.Battery, robot.Battery < 20, ScaleX(robot.CurrentX ?? 0, mapWidthMeters), ScaleY(robot.CurrentY ?? 0, mapHeightMeters),
            robot.State, robot.IsConnected, display, label, tone, display == "suspended", null, false,
            robot.ActiveTripCode, Activity(robot, label), null, null, null);
    }

    public static double ScaleX(double value, double mapWidthMeters) => mapWidthMeters > 0 ? value * MapViewWidth / mapWidthMeters : value;
    public static double ScaleY(double value, double mapHeightMeters) => mapHeightMeters > 0 ? value * MapViewHeight / mapHeightMeters : value;

    private static string SlotSize(RobotTypeResponse type) => type.SlotLengthCm is { } length && type.SlotWidthCm is { } width && type.SlotHeightCm is { } height
        ? $"{length} × {width} × {height} cm" : string.Empty;
    private static string LocationKindName(string kind) => kind switch
    {
        "PHARMACY" => "Phòng thuốc", "STORAGE" => "Kho vật tư", "SPECIMEN" => "Phòng lấy máu",
        "DEPT" => "Khoa", "CHARGER" => "Trạm sạc", "CLEAN_STATION" => "Trạm lau", "WASTE_STATION" => "Trạm rác",
        "WASTE_POINT" => "Điểm gom rác", "CORRIDOR" => "Hành lang", _ => kind
    };
    private static string Color(string type) => type switch
    {
        "MED_CART" => "#2563eb", "SUPPLY_CART" => "#0ea5a4", "WASTE_CART" => "#a16207", "CLEAN_BOT" => "#7c3aed", _ => "#64748b"
    };
    private static string DisplayState(string state, bool connected) => !connected ? "offline" : state switch
    {
        "AVAILABLE" => "idle", "ON_TRIP" => "moving", "CHARGING" => "charging", "ERROR" => "fault",
        "MAINTENANCE" => "maintenance", "INACTIVE" => "suspended", _ => "idle"
    };
    private static (string Label, string Tone) StatePresentation(string state) => state switch
    {
        "idle" => ("Sẵn sàng", "ok"), "moving" => ("Đang chạy", "accent"), "charging" => ("Đang sạc", "accent"),
        "fault" => ("Báo lỗi", "crit"), "maintenance" => ("Bảo trì", "warn"), "suspended" => ("Tạm ngưng", "pause"),
        "offline" => ("Mất kết nối", "crit"), _ => ("Không rõ", "muted")
    };
    private static string Activity(RobotListItemResponse robot, string label) => robot.ActiveTripCode is { } trip
        ? $"{label} · {trip}" : robot.IsConnected ? label : "Không nhận được trạng thái";
}
