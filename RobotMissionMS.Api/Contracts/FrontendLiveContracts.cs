using RobotMissionMS.Business.Features.Configuration.DTOs;
using RobotMissionMS.Business.Features.Floors.DTOs;
using RobotMissionMS.Business.Features.Items.DTOs;
using RobotMissionMS.Business.Features.Locations.DTOs;
using RobotMissionMS.Business.Features.MissionTypes.DTOs;
using RobotMissionMS.Business.Features.Requests.Services;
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
    string KindName, double? X, double? Y, FrontendRoom? Room, int? Ports);
public sealed record FrontendMapResponse(FrontendMapFloor Floor, double[] ViewBox, double CorridorY,
    IReadOnlyList<FrontendLocation> Locations);
public sealed record FrontendMapFloor(string Code, string Name);
public sealed record FrontendRobotsResponse(IReadOnlyList<FrontendRobot> Robots, IReadOnlyList<object> Humans);
public sealed record FrontendRobot(string Id, string Type, string TypeName, string Color, string Floor, string Home,
    string HomeName, int Slots, int Battery, bool LowBattery, double X, double Y, string Status, bool IsConnected,
    string DisplayState, string StateLabel, string StateTone, bool Suspended, string? Station, bool WaitingForPort,
    string? TripId, string Activity, FrontendAwait? Await, object? Incident, object? Route,
    string? NextNodeId, int? AtStopSeq, DateTime? ReceivedAt);
public sealed record FrontendAwait(string Department, string DepartmentName, int SecondsLeft, int Timeout, IReadOnlyList<FrontendAwaitCell> Cells);
public sealed record FrontendAwaitCell(int Slot, string? TaskId, bool Empty);
public sealed record FrontendRoom(double X, double Y, double W, double H);
public sealed record FrontendConfig(int StopProd, int LowBat, int SchedWait, int Timeout, IReadOnlyDictionary<string, int> Levels,
    IReadOnlyDictionary<string, decimal> W, decimal Beta, IReadOnlyDictionary<string, string> Priorities);

public static class FrontendLiveContractMapper
{
    public static readonly IReadOnlyDictionary<string, string> PriorityLabels = new Dictionary<string, string>
    {
        ["NORMAL"] = "Thường", ["HIGH"] = "Cao", ["URGENT"] = "Khẩn"
    };

    public static FrontendItemsResponse ToFrontendItems(this IReadOnlyList<ItemResponse> items) => new(
        items.Where(item => item.IsActive).Select(item => new FrontendItem(item.Code, item.Name, item.MissionType,
            item.Unit, item.Packaging, item.KgPerUnit, item.MaxQtyPerSlot, item.CapacityLimitNote ?? LimitReason(item.CapacityLimitReason),
            item.KgPerUnit is { } kg ? Math.Round(kg * item.MaxQtyPerSlot, 2) : null,
            item.MaxLoadPerSlotKg is > 0 && item.KgPerUnit is { } load
                ? (int)Math.Round(load * item.MaxQtyPerSlot / item.MaxLoadPerSlotKg.Value * 100m, MidpointRounding.AwayFromZero) : null)).ToList(),
        RequestRowRules.MaxQuantityPerRow);

    public static FrontendMissionTypesResponse ToFrontendMissionTypes(this IReadOnlyList<MissionTypeResponse> types) => new(
        types.Select(type => new FrontendMissionType(type.Code, type.Name, type.Mode, type.RobotType, type.IsActive,
            type.WaitTimeoutSeconds == 0 ? null : type.WaitTimeoutSeconds, type.Description)).ToList());

    public static FrontendRobotTypesResponse ToFrontendRobotTypes(this IReadOnlyList<RobotTypeResponse> types) => new(
        types.Select(type => new FrontendRobotType(type.TypeCode, type.Name, FrontendRobotMapper.Color(type.TypeCode), type.Slots,
            type.MaxLoadPerSlotKg, SlotSize(type), type.MaxPayloadKg, type.PayloadUnit, type.SpeedMs, type.Description)).ToList());

    public static FrontendFloorsResponse ToFrontendFloors(this IReadOnlyList<FloorResponse> floors) => new(
        floors.Where(floor => floor.IsActive).Select(floor => new FrontendFloor(floor.Code, floor.Name,
            FrontendUserContractMapper.ShortFloorName(floor.Name)!, floor.Description)).ToList());

    public static FrontendMapResponse ToFrontendMap(this FloorMapResponse map, IEnumerable<LocationResponse> locations) => new(
        new FrontendMapFloor(map.FloorCode, map.FloorName), [FrontendMapScale.ViewWidth, FrontendMapScale.ViewHeight],
        FrontendMapScale.Y(map.CorridorY ?? map.HeightM / 2, map.HeightM), locations.ToFrontendLocations([map]));

    public static IReadOnlyList<FrontendLocation> ToFrontendLocations(this IEnumerable<LocationResponse> locations, IReadOnlyCollection<FloorMapResponse> maps)
    {
        var nodes = maps.SelectMany(map => map.Nodes.Select(node => (Key: (map.FloorCode, node.Code), Node: node, map.HeightM)))
            .ToDictionary(value => value.Key, value => (value.Node, value.HeightM));
        return locations.Where(location => location.IsActive).Select(location =>
        {
            var placed = nodes.TryGetValue((location.Floor, location.MapNodeCode), out var at);
            return new FrontendLocation(location.Code, location.Name, location.Floor, location.FloorName, location.Kind, LocationKindName(location.Kind),
                placed ? FrontendMapScale.X(at.Node.X) : null, placed ? FrontendMapScale.Y(at.Node.Y, at.HeightM) : null,
                placed ? FrontendMapScale.Room(location, at.HeightM) : null, location.Ports);
        }).ToList();
    }

    public static FrontendConfig ToFrontendConfig(this ConfigurationResponse config) => new(config.PickupLoadingSeconds,
        config.WarningBatteryPercent, config.ScheduleMaxWaitMinutes, config.HeartbeatTimeoutSeconds,
        new Dictionary<string, int>
        {
            ["NORMAL"] = config.NormalPriorityPoints, ["HIGH"] = config.HighPriorityPoints, ["URGENT"] = config.UrgentPriorityPoints
        },
        new Dictionary<string, decimal>
        {
            ["NORMAL"] = config.SchedulerNormalWeight, ["HIGH"] = config.SchedulerHighWeight, ["URGENT"] = config.SchedulerUrgentWeight
        },
        config.SchedulerDistanceBeta, PriorityLabels);

    private static string? LimitReason(string? reason) => reason switch
    {
        "WEIGHT" => "Khối lượng", "VOLUME" => "Thể tích ngăn", "POLICY" => "Quy định", _ => reason
    };
    private static string? SlotSize(RobotTypeResponse type) => type.SlotLengthCm is { } length && type.SlotWidthCm is { } width && type.SlotHeightCm is { } height
        ? $"{length} × {width} × {height} cm" : null;
    private static string LocationKindName(string kind) => kind switch
    {
        "PHARMACY" => "Phòng thuốc (điểm lấy thuốc)", "STORAGE" => "Kho vật tư (điểm lấy vật tư)",
        "SPECIMEN" => "Phòng thu mẫu (điểm lấy mẫu xét nghiệm)", "DEPT" => "Khoa / phòng nhận", "CHARGER" => "Trạm sạc",
        "CLEAN_STATION" => "Trạm CLEAN (sạc)", "WASTE_STATION" => "Trạm rác", "WASTE_POINT" => "Điểm gom rác",
        "CORRIDOR" => "Đoạn hành lang", _ => kind
    };
}
