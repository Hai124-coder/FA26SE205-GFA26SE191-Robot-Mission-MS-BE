using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Incidents;

/// <summary>Incident rules of engine.js (docs/03): types, severity, proposal, options and document code.</summary>
public static class IncidentRules
{
    public const int SelfMax = 3;
    public const int SelfSeconds = 8;
    /// <summary>A1_GRACE of engine.js: "Chờ thêm 2 phút".</summary>
    public const int NotReceivedExtraSeconds = 120;
    /// <summary>A5 "Chờ thêm": the store gets 60 more seconds.</summary>
    public const int PickupExtraSeconds = 60;

    public static readonly IReadOnlySet<string> MissionTypes = new HashSet<string> { "NOT_RECEIVED", "WRONG_SLOT", "PICKUP_SHORT" };
    public static readonly IReadOnlySet<string> SystemTypes = new HashSet<string> { "AI_DOWN", "SCHEDULE_LATE", "BROKER_DOWN" };
    public static readonly IReadOnlySet<string> SelfTypes = new HashSet<string> { "OBSTACLE", "CONGESTION", "WRONG_WAY", "MEET" };

    /// <summary>Actions of incMis(): they decide on the incident itself instead of resolve().</summary>
    public static readonly IReadOnlySet<IncidentAction> DecisionActions = new HashSet<IncidentAction>
    {
        IncidentAction.WaitMore, IncidentAction.GoOn, IncidentAction.GoPartial, IncidentAction.WaitConn, IncidentAction.AsFault, IncidentAction.BrokerUp
    };

    // INC of engine.js.
    public static readonly IReadOnlyDictionary<string, string> TypeNames = new Dictionary<string, string>
    {
        ["DISCONNECTED"] = "Mất kết nối", ["FAULT"] = "Robot báo lỗi", ["LOW_BATTERY"] = "Pin chạm ngưỡng", ["AI_DOWN"] = "AI dispatcher không phản hồi",
        ["SCHEDULE_LATE"] = "Lịch định kỳ quá hạn chờ", ["OBSTACLE"] = "Vật cản trên đường", ["CONGESTION"] = "Đường đông / tắc", ["WRONG_WAY"] = "Robot đi sai hướng",
        ["NOT_RECEIVED"] = "Khoa chưa lấy hàng (người nhận vắng)", ["WRONG_SLOT"] = "Lấy nhầm ngăn của điểm khác", ["PICKUP_SHORT"] = "Điểm lấy chưa xếp đủ hàng",
        ["NO_ROUTE"] = "Không còn đường đi", ["MEET"] = "Hai robot gặp nhau trên một đoạn", ["BROKER_DOWN"] = "MQTT broker ngừng chạy"
    };

    // SELF_STEPS of engine.js.
    public static readonly IReadOnlyDictionary<string, string[]> SelfSteps = new Dictionary<string, string[]>
    {
        ["OBSTACLE"] = ["Chờ vật cản di chuyển", "Thử lại", "Đi vòng qua vật cản"],
        ["CONGESTION"] = ["Chờ đường thông", "Đi đường khác", "Thử lại"],
        ["WRONG_WAY"] = ["Dừng lại", "Tính lại đường", "Quay đầu đúng hướng"],
        ["MEET"] = ["Dừng nhường đường", "Chờ robot kia đi qua", "Đi tiếp"]
    };

    public static bool IsKnown(string type) => TypeNames.ContainsKey(type);
    public static string TypeName(string type) => TypeNames.TryGetValue(type, out var name) ? name : type;

    public static AlertCategory Category(string type) =>
        MissionTypes.Contains(type) ? AlertCategory.Mission : SystemTypes.Contains(type) ? AlertCategory.System : AlertCategory.Robot;

    // INC_SEV of engine.js.
    public static AlertSeverity Severity(string type) => type switch
    {
        "DISCONNECTED" or "FAULT" or "NO_ROUTE" or "BROKER_DOWN" => AlertSeverity.Critical,
        "SCHEDULE_LATE" or "MEET" => AlertSeverity.Info,
        _ => AlertSeverity.Warning
    };

    /// <summary>sevOf(): a robot that could not clear the way itself is critical.</summary>
    public static AlertSeverity Severity(string type, bool selfFailed) => selfFailed ? AlertSeverity.Critical : Severity(type);

    public static string SeverityName(AlertSeverity severity) => severity switch
    {
        AlertSeverity.Critical => "Nghiêm trọng", AlertSeverity.Info => "Thông tin", _ => "Cảnh báo"
    };

    /// <summary>propose() of engine.js (docs/03: B1 cargo at the pickup, B2 cargo on board, B4/B5/B6 the Operator chooses).</summary>
    public static IncidentAction Propose(string type, IncidentCargoState cargo, bool asFault, bool hasRobot, bool hasSpare, bool unsure = false)
    {
        if (!hasRobot) return IncidentAction.Notify;
        if (Look(cargo, unsure)) return IncidentAction.AsFault;
        if (type == "DISCONNECTED" && !asFault) return IncidentAction.WaitConn;
        if (type == "LOW_BATTERY" && !asFault) return IncidentAction.Notify;
        if (type == "NO_ROUTE" && !asFault) return IncidentAction.Resume;
        if (cargo == IncidentCargoState.None) return type == "LOW_BATTERY" ? IncidentAction.Charge : IncidentAction.Maintenance;
        if (cargo == IncidentCargoState.Onboard) return IncidentAction.Human;
        if (hasSpare) return IncidentAction.Reassign;
        return cargo == IncidentCargoState.Route ? IncidentAction.Human : IncidentAction.Requeue;
    }

    /// <summary>incOpts() of engine.js: the choices next to the proposal.</summary>
    public static IReadOnlyList<IncidentAction> Options(string type, IncidentCargoState cargo, bool asFault, bool unsure = false)
    {
        if (Look(cargo, unsure)) return [IncidentAction.AsFault];
        if (type == "NOT_RECEIVED") return [IncidentAction.GoOn, IncidentAction.WaitMore];
        if (type == "PICKUP_SHORT") return [IncidentAction.WaitMore, IncidentAction.GoPartial];
        if (type == "WRONG_SLOT") return [IncidentAction.Human];
        if (type == "DISCONNECTED" && !asFault) return [IncidentAction.WaitConn, IncidentAction.AsFault];
        if (type == "LOW_BATTERY" && !asFault) return [IncidentAction.Notify, IncidentAction.AsFault];
        if (type == "NO_ROUTE" && !asFault) return [IncidentAction.Resume, IncidentAction.AsFault];
        if (type == "BROKER_DOWN") return [IncidentAction.BrokerUp];
        if (SystemTypes.Contains(type)) return [IncidentAction.Notify];
        // B3 the robot could not solve: somebody has cleared the way, so it goes on with its trip and its cargo.
        if (SelfTypes.Contains(type) && !asFault) return [IncidentAction.Resume, .. ByCargo(cargo)];
        return ByCargo(cargo);
    }

    private static IReadOnlyList<IncidentAction> ByCargo(IncidentCargoState cargo) => cargo switch
    {
        IncidentCargoState.Onboard => [IncidentAction.Human],
        IncidentCargoState.Pickup => [IncidentAction.Requeue, IncidentAction.Human],
        IncidentCargoState.Route => [IncidentAction.Reassign, IncidentAction.Human],
        _ => [IncidentAction.Maintenance, IncidentAction.Charge]
    };

    /// <summary>Messages of the robot got lost: B1 and B2 wait until the Operator has looked where the cargo is (asked with AS_FAULT).</summary>
    private static bool Look(IncidentCargoState cargo, bool unsure) => unsure && cargo is IncidentCargoState.Pickup or IncidentCargoState.Onboard;

    /// <summary>docOf() of engine.js: code of the situation in the document of 05/11 and its state (ok, part, prop, none).</summary>
    public static (string Code, string State) Doc(string type, IncidentCargoState cargo, bool asFault, bool selfFailed)
    {
        var fault = cargo == IncidentCargoState.Onboard ? "B2" : "B1";
        return type switch
        {
            "NOT_RECEIVED" => ("A1", "part"), "WRONG_SLOT" => ("A4", "prop"), "PICKUP_SHORT" => ("A5", "prop"),
            "MEET" => ("B7", "none"), "BROKER_DOWN" => ("E4", "none"),
            _ when SelfTypes.Contains(type) => (selfFailed ? "B3 → " + fault : "B3", "ok"),
            "NO_ROUTE" => (asFault ? "B4 → " + fault : "B4", "prop"),
            "DISCONNECTED" => (asFault ? "B5 → " + fault : "B5", "none"),
            "LOW_BATTERY" => (asFault ? "B6 → " + fault : "B6", "none"),
            "FAULT" => (cargo == IncidentCargoState.None ? "B1" : fault, "ok"),
            "SCHEDULE_LATE" => ("E1", "none"), "AI_DOWN" => ("E3", "none"),
            _ => ("—", "none")
        };
    }

    // ACT and actLabel() of engine.js.
    public static string ActionLabel(string type, IncidentAction action) => (type, action) switch
    {
        ("WRONG_SLOT", IncidentAction.Human) => "Cử người mang hàng giao bù cho đúng khoa",
        ("NOT_RECEIVED", IncidentAction.WaitMore) => "Chờ thêm 2 phút (robot đứng chờ tiếp)",
        ("PICKUP_SHORT", IncidentAction.WaitMore) => "Chờ thêm (kho xếp nốt hàng)",
        _ => action switch
        {
            IncidentAction.Reassign => "Giao lại cả chuyến cho robot thay thế",
            IncidentAction.Requeue => "Đưa về hàng chờ, robot khác tự nhận (RESCHEDULED)",
            IncidentAction.Fail => "Đánh dấu thất bại (ghi lý do)",
            IncidentAction.Charge => "Gửi robot về sạc",
            IncidentAction.Maintenance => "Gửi robot đi bảo trì",
            IncidentAction.Notify => "Ghi nhận",
            IncidentAction.Human => "Cử Operator đến giao tay",
            IncidentAction.Resume => "Đường đã thông, cho robot chạy tiếp",
            IncidentAction.WaitMore => "Chờ thêm",
            IncidentAction.GoOn => "Cho robot đi tiếp (ghi giao không thành công)",
            IncidentAction.GoPartial => "Đi với phần đã có, đơn thiếu về hàng chờ",
            IncidentAction.WaitConn => "Chờ robot kết nối lại",
            IncidentAction.AsFault => "Coi như robot hỏng, xử lý theo B1/B2",
            IncidentAction.BrokerUp => "Broker đã chạy lại, kết nối lại các robot",
            _ => ActionCode(action)
        }
    };

    public static string ActionCode(IncidentAction action) => Common.DatabaseNames.Of(action);

    public static bool TryAction(string? text, out IncidentAction action) => Common.DatabaseNames.TryParse(text, out action);
}
