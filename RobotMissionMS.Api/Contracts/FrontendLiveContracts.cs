using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Catalog.Services;
using RobotMissionMS.Business.Features.ChargingSessions.DTOs;
using RobotMissionMS.Business.Features.Configuration.DTOs;
using RobotMissionMS.Business.Features.ChargingStations.DTOs;
using RobotMissionMS.Business.Features.Floors.DTOs;
using RobotMissionMS.Business.Features.Maps.DTOs;
using RobotMissionMS.Business.Features.Items.DTOs;
using RobotMissionMS.Business.Features.Locations.DTOs;
using RobotMissionMS.Business.Features.MissionTypes.DTOs;
using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;

namespace RobotMissionMS.Api.Contracts;

// API-boundary projections consumed by the existing React live-map screens.
// Business DTOs keep database-oriented names and IDs; these preserve the mock contract.
public sealed record FrontendItemsResponse(IReadOnlyList<FrontendItem> Items, int MaxPerRow, string TemplateVersion);
public sealed record FrontendItem(string Code, string Name, string MissionType, string Unit, string? Pack,
    decimal? Kg, int CapPerSlot, string? LimitedBy, decimal? FullSlotKg, int? SlotLoadPct);
public sealed record FrontendMissionTypesResponse(IReadOnlyList<FrontendMissionType> Items);
public sealed record FrontendMissionType(string Code, string Name, string Mode, string RobotType,
    bool Enabled, int? ConfirmTimeout, string? Description, string? PickupKind, IReadOnlyDictionary<string, string> Pickups,
    IReadOnlyDictionary<string, FrontendLocationRef?> PickupOf, int Today);

/// <summary>pickupOf() of engine.js on one floor.</summary>
public sealed record FrontendLocationRef(string Code, string Name);
public sealed record FrontendRobotTypesResponse(IReadOnlyList<FrontendRobotType> Items);
public sealed record FrontendRobotType(string Code, string Name, string Color, int Slots, decimal? SlotKg,
    string? SlotSize, decimal? Payload, string PayloadUnit, decimal? Speed, string? Description, string HomeLabel, string HomeKind, int RobotCount = 0,
    decimal? SlotLiters = null);
public sealed record FrontendFloorsResponse(IReadOnlyList<FrontendFloor> Items);
public sealed record FrontendFloor(string Code, string Name, string ShortName, string? Description, string Mode = "NORMAL",
    bool HasBackground = false, FrontendFloorUsage? Usage = null);

/// <summary>floorUse() of engine.js, only for the Administrator.</summary>
public sealed record FrontendFloorUsage(int Locations, int Robots, int OpenTasks, int Schedules);
public sealed record FrontendFloorCreated(FrontendFloor Floor, int Copied);
public sealed record FrontendFloorUpdated(FrontendFloor Floor, bool Changed);
public sealed record FrontendLocationsResponse(IReadOnlyList<FrontendLocation> Items);
public sealed record FrontendLocation(string Code, string Name, string Floor, string FloorName, string Kind,
    string KindName, double? X, double? Y, FrontendRoom? Room, int? Ports, int? Charging = null, IReadOnlyList<string>? UsedBy = null,
    IReadOnlyList<string>? Blockers = null);
public sealed record FrontendMapResponse(FrontendMapFloor Floor, double[] ViewBox, double CorridorY,
    IReadOnlyList<FrontendLocation> Locations, int Version, string? Background, double[] SizeM, IReadOnlyList<FrontendMapNode> Nodes,
    IReadOnlyList<FrontendMapEdge> Edges);
public sealed record FrontendMapNode(string Code, string Type, double X, double Y);

/// <summary>Length in metres, as docs/02 gives it.</summary>
public sealed record FrontendMapEdge(string Code, string From, string To, double Length, bool Bidirectional, bool Blocked, string? Reason);
public sealed record FrontendMapVersionsResponse(IReadOnlyList<FrontendMapVersion> Items);
public sealed record FrontendMapVersion(int Version, string Status, int Nodes, int Edges, string ImportedAt, string? ImportedBy, string? PublishedAt);
public sealed record FrontendMapImportResponse(FrontendMapVersion Version, IReadOnlyList<string> Warnings, IReadOnlyList<string> AffectedLocations);
public sealed record FrontendChargingStationsResponse(IReadOnlyList<FrontendChargingStation> Items);
public sealed record FrontendChargingStation(string Code, string Name, string Floor, string Kind, string Status, int Ports, int Used, int Free,
    IReadOnlyList<FrontendChargingRobot> Charging, IReadOnlyList<FrontendChargingRobot> Queued);
public sealed record FrontendChargingRobot(string Robot, int Battery, string Since);
/// <summary>GET /charging-sessions: a session by robot and station code, times HH:mm of its day (Vietnam), no GUID.</summary>
public sealed record FrontendChargingSessionsResponse(IReadOnlyList<FrontendChargingSession> Items, int Page, int PageSize, int Total);
public sealed record FrontendChargingSession(string Robot, string Station, string StationName, string Floor, string Date, string QueuedAt,
    string? StartedAt, string? EndedAt, int? BatteryStart, int? BatteryEnd, string Status, string StatusLabel, long WaitSeconds);
public sealed record FrontendMapFloor(string Code, string Name);
public sealed record FrontendRobotsResponse(IReadOnlyList<FrontendRobot> Robots, IReadOnlyList<object> Humans);
public sealed record FrontendRobot(string Id, string Type, string TypeName, string Color, string Floor, string Home,
    string HomeName, int Slots, int Battery, bool LowBattery, double X, double Y, string Status, bool IsConnected,
    string DisplayState, string StateLabel, string StateTone, bool Suspended, string? Station, bool WaitingForPort,
    string? TripId, string Activity, FrontendAwait? Await, object? Incident, object? Route,
    string? NextNodeId, int? AtStopSeq, DateTime? ReceivedAt, string? Note = null, bool OperatorStopped = false);
public sealed record FrontendAwait(string Department, string DepartmentName, int SecondsLeft, int Timeout, IReadOnlyList<FrontendAwaitCell> Cells);
public sealed record FrontendAwaitCell(int Slot, string? TaskId, bool Empty);
public sealed record FrontendRoom(double X, double Y, double W, double H);
public sealed record FrontendConfig(int StopProd, int LowBat, int SchedWait, int Timeout, IReadOnlyDictionary<string, int> Levels,
    IReadOnlyDictionary<string, decimal> W, decimal Beta, IReadOnlyDictionary<string, string> Priorities, int Early, decimal Late, int Gather);

public static class FrontendLiveContractMapper
{
    public static readonly IReadOnlyDictionary<string, string> PriorityLabels = new Dictionary<string, string>
    {
        ["NORMAL"] = "Thường", ["URGENT"] = "Khẩn"
    };

    public static FrontendItemsResponse ToFrontendItems(this IReadOnlyList<ItemResponse> items, string templateVersion) => new(
        items.Select(ToFrontendItem).ToList(), RequestRowRules.MaxQuantityPerRow, templateVersion);

    public static FrontendItem ToFrontendItem(this ItemResponse item) => new(item.Code, item.Name, item.MissionType,
        item.Unit, item.Packaging, item.KgPerUnit, item.MaxQtyPerSlot, item.CapacityLimitNote ?? LimitReason(item.CapacityLimitReason),
        item.KgPerUnit is { } kg ? Math.Round(kg * item.MaxQtyPerSlot, 2) : null,
        item.MaxLoadPerSlotKg is > 0 && item.KgPerUnit is { } load
            ? (int)Math.Round(load * item.MaxQtyPerSlot / item.MaxLoadPerSlotKg.Value * 100m, MidpointRounding.AwayFromZero) : null);

    public static FrontendMissionTypesResponse ToFrontendMissionTypes(this IReadOnlyList<MissionTypeResponse> types,
        IReadOnlyDictionary<string, MissionTypeUsage> usage) => new(types.Select(type => type.ToFrontendMissionType(usage.GetValueOrDefault(type.Code))).ToList());

    /// <summary>MTYPE of engine.js: pickups are the floors with a chosen pickup, pickupOf where the type picks up now, today its tasks created today.</summary>
    public static FrontendMissionType ToFrontendMissionType(this MissionTypeResponse type, MissionTypeUsage? usage) => new(type.Code, type.Name, type.Mode,
        type.RobotType, type.IsActive, type.Mode == "BATCH" && type.WaitTimeoutSeconds > 0 ? type.WaitTimeoutSeconds : null, type.Description,
        type.Mode == "BATCH" ? type.PickupKind : null,
        type.PickupLocations.ToDictionary(pickup => pickup.Floor, pickup => pickup.LocationCode),
        (usage?.PickupOf ?? new Dictionary<string, LocationRef?>()).ToDictionary(pair => pair.Key,
            pair => pair.Value is { } at ? new FrontendLocationRef(at.Code, at.Name) : null),
        usage?.Today ?? 0);

    public static FrontendRobotTypesResponse ToFrontendRobotTypes(this IReadOnlyList<RobotTypeResponse> types, IReadOnlyDictionary<string, int>? counts = null) => new(
        types.Select(type => type.ToFrontendRobotType(counts?.GetValueOrDefault(type.TypeCode) ?? 0)).ToList());

    /// <summary>RTYPE of engine.js; homeKind is the location kind a robot of this type rests at.</summary>
    public static FrontendRobotType ToFrontendRobotType(this RobotTypeResponse type, int robotCount) => new(type.TypeCode, type.Name,
        FrontendRobotMapper.Color(type.TypeCode), type.Slots, type.MaxLoadPerSlotKg, SlotSize(type), type.MaxPayloadKg, type.PayloadUnit, type.SpeedMs,
        type.Description, type.HomeLabel ?? type.Name, type.HomeStationType == "CLEAN" ? "CLEAN_STATION" : "CHARGER", robotCount,
        type.SlotLengthCm is { } length && type.SlotWidthCm is { } width && type.SlotHeightCm is { } height ? Math.Round(length * width * height / 1000m, 1) : null);

    public static FrontendFloorsResponse ToFrontendFloors(this IReadOnlyList<FloorResponse> floors, bool withUsage = false) => new(
        floors.Where(floor => floor.IsActive).Select(floor => floor.ToFrontendFloor(withUsage)).ToList());

    public static FrontendFloor ToFrontendFloor(this FloorResponse floor, bool withUsage) => new(floor.Code, floor.Name,
        FrontendUserContractMapper.ShortFloorName(floor.Name)!, floor.Description, floor.OperationMode, floor.HasBackground,
        withUsage && floor.Usage is { } usage ? new FrontendFloorUsage(usage.Locations, usage.Robots, usage.OpenTasks, usage.Schedules) : null);

    public static FrontendMapResponse ToFrontendMap(this FloorMapResponse map, IEnumerable<LocationResponse> locations) => new(
        new FrontendMapFloor(map.FloorCode, map.FloorName), [FrontendMapScale.ViewWidth, FrontendMapScale.ViewHeight],
        FrontendMapScale.Y(map.CorridorY ?? map.HeightM / 2, map.HeightM), locations.ToFrontendLocations([map]), map.VersionNo,
        map.BackgroundImagePath, [map.WidthM, map.HeightM],
        map.Nodes.Select(node => new FrontendMapNode(node.Code, node.NodeType, FrontendMapScale.X(node.X), FrontendMapScale.Y(node.Y, map.HeightM))).ToList(),
        map.Edges.Select(edge => new FrontendMapEdge(edge.Code, edge.From, edge.To, Math.Round(edge.DistanceMeters, 1), edge.IsBidirectional,
            edge.IsBlocked, edge.BlockReason)).ToList());

    public static FrontendMapVersion ToFrontendMapVersion(this MapVersionResponse version) => new(version.VersionNo, version.Status,
        version.NodeCount, version.EdgeCount, Stamp(version.ImportedAt), version.ImportedBy,
        version.PublishedAt is { } at ? Stamp(at) : null);

    public static FrontendChargingStation ToFrontendChargingStation(this ChargingStationResponse station) => new(station.Code, station.Name,
        station.Floor, station.StationType == "CLEAN" ? "CLEAN_STATION" : "CHARGER", station.Status, station.Capacity, station.UsedPorts,
        station.FreePorts,
        station.ChargingRobots.Select(robot => new FrontendChargingRobot(robot.RobotCode, robot.Battery, VietnamTime.Clock(robot.StartedAt))).ToList(),
        station.QueuedRobots.Select(robot => new FrontendChargingRobot(robot.RobotCode, robot.Battery, VietnamTime.Clock(robot.QueuedAt))).ToList());

    public static FrontendChargingSession ToFrontendChargingSession(this ChargingSessionResponse session) => new(session.RobotCode, session.StationCode,
        session.Station, session.Floor, VietnamTime.Local(session.QueuedAt).ToString("dd'/'MM"), VietnamTime.Clock(session.QueuedAt),
        session.StartedAt is { } started ? VietnamTime.Clock(started) : null, session.EndedAt is { } ended ? VietnamTime.Clock(ended) : null,
        session.BatteryAtStart, session.BatteryAtEnd, session.Status, session.Status switch
        {
            "QUEUED" => "Đang về trạm", "CHARGING" => "Đang sạc", "COMPLETED" => "Sạc xong", _ => "Ngắt sạc"
        }, session.WaitingDurationSeconds);

    public static IReadOnlyList<FrontendLocation> ToFrontendLocations(this IEnumerable<LocationResponse> locations, IReadOnlyCollection<FloorMapResponse> maps)
    {
        var nodes = maps.SelectMany(map => map.Nodes.Select(node => (Key: (map.FloorCode, node.Code), Node: node, map.HeightM)))
            .ToDictionary(value => value.Key, value => (value.Node, value.HeightM));
        return locations.Where(location => location.IsActive).Select(location =>
        {
            var placed = nodes.TryGetValue((location.Floor, location.MapNodeCode), out var at);
            return new FrontendLocation(location.Code, location.Name, location.Floor, location.FloorName, location.Kind, LocationKindName(location.Kind),
                placed ? FrontendMapScale.X(at.Node.X) : null, placed ? FrontendMapScale.Y(at.Node.Y, at.HeightM) : null,
                placed ? FrontendMapScale.Room(location, at.HeightM) : null, location.Ports, location.Charging, location.UsedBy,
                location.Blockers);
        }).ToList();
    }

    public static FrontendConfig ToFrontendConfig(this ConfigurationResponse config) => new(config.PickupLoadingSeconds,
        config.WarningBatteryPercent, config.ScheduleMaxWaitMinutes, config.HeartbeatTimeoutSeconds,
        new Dictionary<string, int>
        {
            ["NORMAL"] = config.NormalPriorityPoints, ["URGENT"] = config.UrgentPriorityPoints
        },
        new Dictionary<string, decimal>
        {
            ["NORMAL"] = config.SchedulerNormalWeight, ["URGENT"] = config.SchedulerUrgentWeight
        },
        config.SchedulerDistanceBeta, PriorityLabels, config.SchedulerEarlyMinutes, config.SchedulerGraceSeconds / 60m, config.SchedulerGatherSeconds);

    private static string? LimitReason(string? reason) => reason switch
    {
        "WEIGHT" => "Khối lượng", "VOLUME" => "Thể tích ngăn", "POLICY" => "Quy định", _ => reason
    };
    private static string? SlotSize(RobotTypeResponse type) => type.SlotLengthCm is { } length && type.SlotWidthCm is { } width && type.SlotHeightCm is { } height
        ? $"{length} × {width} × {height} cm" : null;
    private static string Stamp(DateTime utc) => VietnamTime.Local(utc).ToString("dd'/'MM HH':'mm");

    private static string LocationKindName(string kind) => kind switch
    {
        "PHARMACY" => "Phòng thuốc (điểm lấy thuốc)", "STORAGE" => "Kho vật tư (điểm lấy vật tư)",
        "SPECIMEN" => "Phòng thu mẫu (điểm lấy mẫu xét nghiệm)", "DEPT" => "Khoa / phòng nhận", "CHARGER" => "Trạm sạc",
        "CLEAN_STATION" => "Trạm CLEAN (sạc)", "WASTE_STATION" => "Trạm rác", "WASTE_POINT" => "Điểm gom rác",
        "CORRIDOR" => "Đoạn hành lang", _ => kind
    };
}

/// <summary>Body of saveLoc() in the web: x, y in pixels of the 1000 × 440 floor plan, as the mock keeps them.</summary>
public sealed record FrontendLocationSave(string? Code, string? Name, string? Floor, string? Kind, double? X, double? Y, int? Ports,
    string? MapNodeCode = null, string? Description = null)
{
    public bool InView => X is null && Y is null
        || X is >= 0 and <= FrontendMapScale.ViewWidth && Y is >= 0 and <= FrontendMapScale.ViewHeight;

    public CreateLocationRequest ToCreateRequest() => new()
    {
        Code = Code, Name = Name, Floor = Floor, Kind = Kind, MapNodeCode = MapNodeCode, Description = Description, Ports = Ports,
        X = X / FrontendMapScale.PixelsPerMeter, Y = Y / FrontendMapScale.PixelsPerMeter
    };

    public UpdateLocationRequest ToUpdateRequest() => new()
    {
        Name = Name, Floor = Floor, Kind = Kind, MapNodeCode = MapNodeCode, Description = Description, Ports = Ports,
        X = X / FrontendMapScale.PixelsPerMeter, Y = Y / FrontendMapScale.PixelsPerMeter
    };
}

public sealed record FrontendLocationUpdated(FrontendLocation Location, bool Changed);
