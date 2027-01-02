using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Incidents;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Api.Contracts;

/// <summary>summaryDto and detailDto of the mock (handlers/incidents.js), with the words of engine.js.</summary>
public static class FrontendIncidentMapper
{
    public static object ToFrontend(this IncidentListResponse list, DateTime now) => new
    {
        filter = list.Filter,
        filters = list.Filters.Select(item => new { key = item.Key, label = FilterLabel(item.Key), count = item.Count }).ToList(),
        items = list.Items.Select(item => Summary(item, now)).ToList(),
        defaultId = list.DefaultId,
        stats = list.Stats.ToFrontend()
    };

    public static object ToFrontend(this IncidentStatsResponse stats) => new
    {
        open = stats.Open, oldestOpenSeconds = stats.OldestOpenSeconds, resolved = stats.Resolved, byOperator = stats.ByOperator, auto = stats.Auto,
        avgOperatorSeconds = stats.AvgOperatorSeconds, deliveredByHuman = stats.DeliveredByHuman, total = stats.Total
    };

    /// <summary>live: the latest state of the robot, for the countdown of A1.</summary>
    public static object ToFrontend(this IncidentDetailResponse incident, RobotLiveView? live, DateTime now)
    {
        var summary = (Dictionary<string, object?>)Summary(incident, now);
        var phase = PhaseKey(incident.Phase);
        var robot = incident.RobotCode;
        summary["selfFailed"] = incident.SelfFailed;
        summary["robotExists"] = incident.RobotExists;
        summary["robotLabel"] = robot;
        summary["detectedAt"] = VietnamTime.When(incident.DetectedAt, now, seconds: true);
        summary["openSeconds"] = incident.Open ? (int?)Math.Round((now - incident.DetectedAt).TotalSeconds) : null;
        summary["resolvedAfterSeconds"] = !incident.Open && incident.ResolvedAt is { } resolved ? (int?)Math.Round((resolved - incident.DetectedAt).TotalSeconds) : null;
        summary["disconnectTimeout"] = incident.Type == "DISCONNECTED" ? incident.HeartbeatTimeoutSeconds : null;
        summary["cargoNote"] = IncidentRules.MissionTypes.Contains(incident.Type) ? Rich(MissionText(incident, live)) : robot is not null ? Rich(CargoText(incident) + Place(incident, live)) : null;
        summary["remaining"] = incident.Cargo == IncidentCargoState.Route ? Array.Empty<object>() : incident.Remaining.Select(mission => new { id = mission.Code, departmentName = mission.DepartmentName, priority = DatabaseNames.Of(mission.Priority) }).ToList();
        summary["stopsLeft"] = incident.StopsLeft;
        summary["timeline"] = incident.Timeline.Select(entry => new { time = VietnamTime.When(entry.At, now, seconds: true), text = entry.Text, who = entry.Who }).ToList();
        summary["resolution"] = phase == "done" ? new { text = incident.Resolution ?? string.Empty, by = incident.ResolvedBy ?? string.Empty } : null;
        summary["self"] = phase == "self" ? new
        {
            max = IncidentRules.SelfMax, tries = incident.SelfTries, steps = IncidentRules.SelfSteps.GetValueOrDefault(incident.Type) ?? [],
            secondsLeft = incident.SelfNextTryAt is { } next ? (int?)Math.Max(0, (int)Math.Ceiling((next - now).TotalSeconds)) : null
        } : null;
        summary["human"] = phase == "human" ? Human(incident, now) : null;
        summary["decision"] = phase == "decide" ? Decision(incident) : null;
        return summary;
    }

    public static object? ToFrontendRobotIncident(string? code, string? type, string? phase) => code is null || type is null ? null : new
    {
        id = code, type, typeName = IncidentRules.TypeName(type), phase = phase is not null && DatabaseNames.TryParse(phase, out IncidentPhase value) ? PhaseKey(value) : "decide"
    };

    private static object Summary(IncidentSummaryResponse incident, DateTime now)
    {
        var (docCode, docState) = IncidentRules.Doc(incident.Type, incident.Cargo, incident.AsFault, incident.SelfFailed);
        var (docLabel, docTone) = DocState(docState);
        var phase = PhaseKey(incident.Phase);
        var (phaseLabel, phaseTone) = PhaseLabel(phase);
        var severity = SeverityKey(incident.Severity);
        return new Dictionary<string, object?>
        {
            ["id"] = incident.Id, ["type"] = incident.Type, ["typeName"] = IncidentRules.TypeName(incident.Type), ["category"] = DatabaseNames.Of(incident.Category),
            ["categoryName"] = CategoryName(incident.Category), ["robotId"] = incident.RobotCode ?? "—", ["status"] = incident.Open ? "OPEN" : "RESOLVED",
            ["time"] = VietnamTime.When(incident.DetectedAt, now),
            ["severity"] = new { key = severity, label = IncidentRules.SeverityName(incident.Severity), tone = severity == "info" ? "muted" : severity },
            ["phase"] = new { key = phase, label = phaseLabel, tone = phaseTone },
            ["doc"] = new { code = docCode, label = docLabel, tone = docTone, note = DocNote(docCode) }
        };
    }

    private static object Human(IncidentDetailResponse incident, DateTime now)
    {
        var low = incident.Type == "LOW_BATTERY";
        var mode = HumanMode(incident);
        return new
        {
            name = incident.HumanName,
            doing = mode switch
            {
                "deliver" => "đang tới chỗ robot, lấy hàng trong robot và giao các điểm còn lại bằng tay",
                "pickup" => "đang tới điểm lấy hàng, lấy hàng và giao tay",
                "fix" => "đang mang hàng bị lấy nhầm giao bù cho đúng khoa",
                "none" => "đang tới kiểm tra robot, không còn hàng phải giao tay",
                _ => "đang làm nốt các điểm còn lại"
            },
            elapsedSeconds = incident.HumanSince is { } since ? (int)Math.Round((now - since).TotalSeconds) : 0,
            confirm = incident.Type == "WRONG_SLOT"
                ? new { label = "Đã giao bù xong", after = (string?)null, hint = (string?)null }
                : new
                {
                    label = $"{mode switch { "none" => "Đã kiểm tra, không còn hàng phải giao", "route" => "Đã làm nốt các điểm còn lại", _ => "Đã lấy hết hàng và giao tay xong" }}, robot {(low ? "về sạc" : "đi bảo trì")}",
                    after = (string?)(low ? "CHARGE" : "MAINTENANCE"),
                    hint = mode is "none" or "route" ? null : $"Không xuất kho lần 2. Lấy hết hàng ra khỏi robot rồi robot mới đi{(low ? " sạc" : " bảo trì")} (B2)."
                }
        };
    }

    private static object Decision(IncidentDetailResponse incident)
    {
        var proposal = incident.Proposal ?? IncidentAction.Notify;
        return new
        {
            proposal = new
            {
                action = DatabaseNames.Of(proposal), label = IncidentRules.ActionLabel(incident.Type, proposal),
                target = incident.ProposalTarget is { } target ? new { id = target, battery = incident.ProposalTargetBattery ?? 0 } : null,
                note = proposal == IncidentAction.Requeue ? "không còn robot cùng loại rảnh trên tầng (BR-24); có thể thay bằng cử người tới giao tay"
                    : proposal == IncidentAction.Human && incident.Cargo == IncidentCargoState.Route ? "không còn robot cùng loại rảnh" : null
            },
            why = (incident.Options.Contains(IncidentAction.Resume) && IncidentRules.SelfTypes.Contains(incident.Type) ? "Đường đã thông thì cho robot chạy tiếp: robot giữ nguyên hàng và đi nốt chuyến. " : string.Empty) + Why(incident),
            options = incident.Options.Where(action => action != proposal).Select(action => new
            {
                action = DatabaseNames.Of(action), label = IncidentRules.ActionLabel(incident.Type, action),
                disabled = Disabled(incident, action) is not null,
                disabledReason = Disabled(incident, action)
            }).ToList(),
            humanTask = incident.Type == "WRONG_SLOT" ? "gọi khoa xác nhận rồi mang hàng bị lấy nhầm giao bù cho đúng khoa" : incident.Cargo switch
            {
                IncidentCargoState.Onboard => "tới chỗ robot, lấy hàng trong robot và giao các điểm còn lại bằng tay",
                IncidentCargoState.Pickup => "tới điểm lấy hàng, lấy hàng và giao bằng tay",
                _ => "tới làm nốt các điểm còn lại"
            },
            operators = incident.Operators.Select(user => new { name = user.Name, busyWith = user.BusyWith, isMe = user.IsMe }).ToList(),
            // Asked together with AS_FAULT; null when the sensors of the robot told where the cargo is.
            cargoCheck = incident.CargoCheck is { } check ? new
            {
                pickupName = check.PickupName, canBeAtPickup = check.CanBeAtPickup,
                tasks = check.Missions.Select(mission => new
                {
                    id = mission.Code, departmentName = mission.DepartmentName, slot = mission.Slot, itemName = mission.ItemName, quantity = mission.Quantity, unit = mission.Unit
                }).ToList()
            } : null
        };
    }

    // cargoText() of engine.js.
    private static string CargoText(IncidentDetailResponse incident)
    {
        var pickup = incident.PickupName ?? "điểm lấy hàng";
        return (incident.CargoCheck is null ? string.Empty : "Theo tin cuối cùng của robot: ") + incident.CargoNow switch
        {
            IncidentCargoState.Onboard => $"<b>Hàng đã lên robot.</b> Robot đã lấy hàng ở {pickup}, hàng đang nằm trong robot {incident.RobotCode}.",
            IncidentCargoState.Pickup => $"<b>Hàng còn ở điểm lấy hàng</b> ({pickup}). Robot chưa lấy hàng nên hàng chưa bị ảnh hưởng.",
            IncidentCargoState.Route => $"<b>Chuyến định kỳ, không chở hàng.</b> Còn {incident.StopsLeft.Count} điểm chưa đi qua.",
            _ => "<b>Robot không chở hàng</b> (không còn điểm giao nào)."
        };
    }

    /// <summary>Where the robot is, for whoever has to walk up to it: in a room, or in the corridor near one.</summary>
    private static string Place(IncidentDetailResponse incident, RobotLiveView? live)
    {
        var (x, y) = live?.State is { } state ? (state.X, state.Y) : (incident.RobotX, incident.RobotY);
        if (x is not { } left || y is not { } bottom || incident.Rooms.Count == 0) return string.Empty;
        var (name, away) = incident.Rooms.Select(room => (room.Name, Away: room.DistanceTo(left, bottom))).MinBy(room => room.Away);
        return $" {incident.RobotCode} {(incident.RobotConnected ? "đang ở" : "lần cuối thấy ở")} {(away > 0 ? "gần " : string.Empty)}{name}.";
    }

    // misText() of engine.js. The countdown is the grace time the robot reports after its own wait ran out.
    private static string MissionText(IncidentDetailResponse incident, RobotLiveView? live)
    {
        var robot = incident.RobotCode ?? string.Empty;
        switch (incident.Type)
        {
            case "NOT_RECEIVED":
                var wait = live?.State is { Status: "AT_STOP", Wait: { Phase: "TIMEOUT" } value } state && state.AtNodeId == incident.StopLocationCode ? value : null;
                var countdown = incident.Open && wait is not null ? $" Không chọn trong <b>{Clock(wait.LeftSec)}</b> thì robot tự đi tiếp." : string.Empty;
                return $"<b>{robot} đang đứng ở {incident.StopLocationName}</b>, {incident.Remaining.Count} ngăn vẫn còn hàng.{countdown}";
            case "WRONG_SLOT":
                if (incident.Remaining.FirstOrDefault() is not { } taken) return string.Empty;
                return $"<b>Ngăn {taken.Slot} ({taken.Code}: {taken.ItemName} × {taken.Quantity} {taken.Unit}) của {taken.DepartmentName}</b> bị lấy ra ở {incident.StopLocationName}. "
                    + $"Robot vẫn đi tiếp; tới {taken.DepartmentName} ngăn đó đã trống nên robot bỏ qua.";
            default:
                return $"<b>{robot} đang đứng ở {incident.PickupName}</b>. {string.Join(", ", incident.Remaining.Select(mission => $"Ngăn {mission.Slot} ({mission.Code})"))} chưa có hàng. "
                    + "Không phản hồi thì robot đứng chờ tại chỗ.";
        }
    }

    private static string? Disabled(IncidentDetailResponse incident, IncidentAction action) => action switch
    {
        IncidentAction.Reassign when !incident.HasSpare => "Không có robot cùng loại đang rảnh và đủ pin",
        IncidentAction.Resume when !incident.RobotConnected => "Robot đang mất kết nối nên chưa nhận được lệnh chạy tiếp",
        _ => null
    };

    // cargoWhy() of engine.js.
    private static string Why(IncidentDetailResponse incident) => incident.Type switch
    {
        "NOT_RECEIVED" => "Operator gọi khoa kiểm tra rồi chọn chờ thêm hoặc cho robot đi tiếp. Không phản hồi trong 2 phút thì robot tự đi tiếp. Đơn còn hàng ghi DELIVERY_FAILED (người nhận vắng), robot giao nốt các điểm còn lại rồi mang hàng về điểm lấy; sau đó Operator chọn giao lại hoặc huỷ ở Hàng chờ.",
        "WRONG_SLOT" => "Operator gọi khoa để xác nhận, rồi cử người mang hàng giao bù cho đúng khoa. Đơn đó ghi là đã giao tay.",
        "PICKUP_SHORT" => "Chờ thêm để kho xếp nốt, hoặc cho robot đi với phần đã có và đưa đơn thiếu về hàng chờ. Không phản hồi thì robot đứng chờ tại chỗ.",
        "DISCONNECTED" when !incident.AsFault => "Robot kết nối lại thì sự cố tự đóng. Chờ lâu mà robot chưa kết nối lại thì Operator chọn xử lý như robot hỏng."
            + (incident.CargoCheck is null ? string.Empty : " Robot mất mạng có thể vẫn đang chạy, nên cần tới xem hàng đang ở đâu trước."),
        "BROKER_DOWN" => "Robot đang chạy vẫn đi tiếp chuyến đã nhận và giữ lại các tin chưa gửi. Báo IT bật lại broker; robot tự nối lại, gửi bù, rồi Operator bấm xác nhận.",
        "AI_DOWN" => "Robot vẫn tự đi: hệ thống xếp bằng thuật toán dự phòng (đơn Khẩn trước, mỗi chuyến một đơn) cho tới khi AI chạy lại.",
        "SCHEDULE_LATE" => "Lịch không bị bỏ: robot rảnh đầu tiên đúng loại sẽ chạy lượt này. Operator chỉ cần ghi nhận.",
        _ when incident.CargoUnsure => "Hệ thống bị thiếu tin từ robot nên chưa biết hàng đang ở đâu. Xem ngăn của robot, gọi khoa rồi chọn.",
        "LOW_BATTERY" when !incident.AsFault => "Robot vẫn chạy nốt chuyến rồi về sạc. Nếu thấy không kịp, Operator chọn xử lý như robot hỏng.",
        "NO_ROUTE" when !incident.AsFault => "Robot dừng ở điểm gần nhất. Khi đoạn đường được mở lại thì cho robot chạy tiếp; không mở được thì xử lý như robot hỏng.",
        _ when incident.CargoNow != incident.Cargo => "Robot không còn hàng phải lấy ra. Cử người tới kiểm tra, rồi đưa robot đi bảo trì hoặc sạc.",
        _ => incident.Cargo switch
        {
            IncidentCargoState.Onboard => "Robot khác không lấy lại được hàng trong robot hỏng và kho không xuất lần 2, nên cử người tới lấy hàng ra giao tay. Lấy hết hàng rồi robot mới đi bảo trì.",
            IncidentCargoState.Pickup => "Có robot cùng loại rảnh thì hệ thống tự giao cả chuyến, chạy lại từ điểm lấy. Không có thì Operator chọn cử người giao tay hoặc trả về hàng chờ, robot nào rảnh trước thì nhận.",
            IncidentCargoState.Route => "Giao phần điểm còn lại cho robot cùng loại, hoặc cử người làm nốt. Bỏ lượt này thì lịch kế tiếp vẫn chạy.",
            _ => "Không có hàng cần xử lý, chỉ cần đưa robot đi bảo trì hoặc sạc."
        }
    };

    // DOC_NOTE of engine.js.
    private static string DocNote(string code) => code.Length < 2 ? string.Empty : code[..2] switch
    {
        "A1" => "Đề xuất chưa chốt: cho huỷ sau khi hàng về kho; thất bại 2 lần thì không tự giao lại.",
        "A4" or "A5" or "B4" => "Đề xuất, chờ nhóm chốt.",
        "B5" => "Chưa chốt: mất kết nối bao lâu thì coi như robot hỏng để chuyển sang B1/B2. Prototype để Operator tự chọn.",
        "B6" => "Chưa chốt ngưỡng pin và cách xử lý. Đề xuất cũ: dưới 10% thì coi là sự cố.",
        "E1" => "Chưa có hướng.",
        "B7" => "Chưa có luật, đã gác từ 31/10. Prototype cho robot đến sau dừng chờ rồi đi tiếp.",
        "E4" => "Chưa có hướng. Prototype: Operator xác nhận broker chạy lại thì robot kết nối lại.",
        "E3" => "Chưa có hướng. Phương án dự phòng đã bị bỏ khỏi Design Brief vì FinalV2 không có.",
        _ => string.Empty
    };

    // DOCST of engine.js.
    public static (string Label, string Tone) DocState(string state) => state switch
    {
        "ok" => ("Đã có hướng", "ok"), "part" => ("Có hướng, còn chỗ chờ chốt", "warn"), "prop" => ("Đề xuất, chờ chốt", "accent"), _ => ("Chưa có hướng", "crit")
    };

    private static (string Label, string Tone) PhaseLabel(string phase) => phase switch
    {
        "self" => ("Robot tự xử lý", "warn"), "human" => ("Đang giao tay", "accent"), "done" => ("Đã xử lý", "ok"), _ => ("Chờ Operator", "crit")
    };

    private static string PhaseKey(IncidentPhase phase) => phase switch
    {
        IncidentPhase.Self => "self", IncidentPhase.Human => "human", IncidentPhase.Done => "done", _ => "decide"
    };

    private static string SeverityKey(AlertSeverity severity) => severity switch
    {
        AlertSeverity.Critical => "crit", AlertSeverity.Info => "info", _ => "warn"
    };

    private static string CategoryName(AlertCategory category) => category switch
    {
        AlertCategory.Mission => "Nhiệm vụ", AlertCategory.System => "Hệ thống", _ => "Robot"
    };

    private static string FilterLabel(string key) => key switch
    {
        "open" => "Đang mở", "ROBOT" => "Robot", "MISSION" => "Nhiệm vụ", "SYSTEM" => "Hệ thống", _ => "Tất cả"
    };

    private static string HumanMode(IncidentDetailResponse incident) => incident.Type == "WRONG_SLOT" ? "fix" : incident.CargoNow switch
    {
        IncidentCargoState.Onboard => "deliver", IncidentCargoState.Pickup => "pickup", IncidentCargoState.None => "none", _ => "route"
    };

    /// <summary>rich() of the mock: "&lt;b&gt;bold&lt;/b&gt; plain" as [{ text, bold }].</summary>
    private static List<object> Rich(string html) => System.Text.RegularExpressions.Regex.Split(html, "(<b>.*?</b>)").Where(part => part.Length > 0)
        .Select(part => part.StartsWith("<b>", StringComparison.Ordinal) ? (object)new { text = part[3..^4], bold = true } : new { text = part }).ToList();

    private static string Clock(int seconds) => $"{Math.Max(0, seconds) / 60}:{Math.Max(0, seconds) % 60:00}";
}
