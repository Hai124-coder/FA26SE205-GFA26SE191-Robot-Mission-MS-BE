using System.Text;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ActivityLogs.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Query of GET /logs and /logs/export (SC-07): who is a full name or "Hệ thống", act a label of the screen.</summary>
public sealed class FrontendLogQuery
{
    public string? Who { get; init; }
    public string? Act { get; init; }
    public string? Q { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = FrontendLogContractMapper.PageSize;

    public ActivityLogQuery ToQuery(int? pageSize = null)
    {
        var who = Who?.Trim();
        var act = Act?.Trim();
        var q = Q?.Trim();
        return new ActivityLogQuery
        {
            System = who == FrontendLogContractMapper.SystemName,
            Who = string.IsNullOrEmpty(who) || who == "all" || who == FrontendLogContractMapper.SystemName ? null : who,
            Actions = string.IsNullOrEmpty(act) || act == "all" ? null : FrontendLogContractMapper.CodesOf(act),
            Q = string.IsNullOrEmpty(q) ? null : q,
            QActions = string.IsNullOrEmpty(q) ? null : FrontendLogContractMapper.CodesContaining(q),
            From = From, To = To, Page = Page, PageSize = pageSize ?? PageSize
        };
    }
}

public sealed record FrontendLogsResponse(IReadOnlyList<FrontendLog> Items, int Page, int PageSize, int Total,
    IReadOnlyList<string> Actors, IReadOnlyList<string> Actions);

/// <summary>One line of S.logs of engine.js: t is HH:MM (with the day when it is not today), at the full local time.</summary>
public sealed record FrontendLog(long Id, string T, string At, string Who, string Role, string Act, string Obj);

public static class FrontendLogContractMapper
{
    public const int PageSize = 300;
    public const string SystemName = "Hệ thống";

    private static readonly IReadOnlyDictionary<string, string> Roles = new Dictionary<string, string>
    {
        ["OPERATOR"] = "Operator", ["SUPERVISOR"] = "Supervisor", ["ADMIN"] = "Administrator"
    };

    // Same words as log() of engine.js where the mock has the action.
    private static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        ["AUTH_LOGIN"] = "Đăng nhập", ["AUTH_LOGOUT"] = "Đăng xuất", ["PASSWORD_CHANGED"] = "Đổi mật khẩu",
        ["PASSWORD_RESET_REQUESTED"] = "Yêu cầu đặt lại mật khẩu", ["PASSWORD_RESET_REQUEST_CANCELLED"] = "Huỷ yêu cầu đặt lại mật khẩu",
        ["PASSWORD_RESET_REQUEST_REJECTED"] = "Từ chối yêu cầu đặt lại mật khẩu", ["USER_PASSWORD_RESET"] = "Đặt lại mật khẩu",
        ["USER_CREATED"] = "Thêm người dùng", ["USER_UPDATED"] = "Sửa người dùng", ["USER_STATUS_CHANGED"] = "Khoá / mở khoá người dùng",
        ["USER_DELETED"] = "Xoá người dùng",
        ["FLOOR_CREATED"] = "Thêm tầng", ["FLOOR_UPDATED"] = "Sửa tầng", ["FLOOR_DELETED"] = "Xoá tầng",
        ["FLOOR_MAINTENANCE_ON"] = "Bảo trì tầng", ["FLOOR_MAINTENANCE_OFF"] = "Tầng hoạt động lại",
        ["LOCATION_CREATED"] = "Thêm vị trí", ["LOCATION_UPDATED"] = "Sửa vị trí", ["LOCATION_DELETED"] = "Xoá vị trí",
        ["LOCATION_STATUS_CHANGED"] = "Tắt vị trí", ["CHARGING_STATION_CREATED"] = "Thêm trạm sạc", ["CHARGING_STATION_UPDATED"] = "Sửa trạm sạc",
        ["MAP_VERSION_IMPORTED"] = "Tải bản đồ dẫn đường", ["MAP_VERSION_PUBLISHED"] = "Phát hành bản đồ",
        ["MAP_EDGE_BLOCKED"] = "Khoá đoạn đường", ["MAP_EDGE_UNBLOCKED"] = "Mở đoạn đường",
        ["ROBOT_CREATED"] = "Đăng ký robot", ["ROBOT_UPDATED"] = "Sửa robot", ["ROBOT_DECOMMISSIONED"] = "Ngừng dùng robot", ["ROBOT_RESTORED"] = "Dùng lại robot",
        ["ROBOT_SUSPENDED"] = "Tạm ngưng robot", ["ROBOT_SUSPEND_REQUESTED"] = "Hẹn tạm ngưng robot", ["ROBOT_RESUMED"] = "Kích hoạt lại robot",
        ["ROBOT_MAINTENANCE_ENTERED"] = "Gửi bảo trì", ["ROBOT_BACK_IN_SERVICE"] = "Đưa về hoạt động", ["ROBOT_CHARGE_REQUESTED"] = "Gửi đi sạc",
        ["ROBOT_TYPE_UPDATED"] = "Sửa loại robot", ["ROBOT_COMPARTMENT_EMPTY"] = "Cảm biến xác nhận giao hàng",
        ["ROBOT_BATTERY_LOW"] = "Pin thấp", ["ROBOT_BATTERY_CRITICAL"] = "Pin thấp",
        ["ITEM_CREATED"] = "Thêm mặt hàng", ["ITEM_UPDATED"] = "Sửa mặt hàng", ["ITEM_ENABLED"] = "Bật mặt hàng", ["ITEM_DISABLED"] = "Tắt mặt hàng",
        ["MISSION_TYPE_UPDATED"] = "Sửa loại nhiệm vụ", ["MISSION_TYPE_ENABLED"] = "Bật loại nhiệm vụ", ["MISSION_TYPE_DISABLED"] = "Tắt loại nhiệm vụ",
        ["SYSTEM_CONFIGURATION_UPDATED"] = "Sửa cấu hình",
        ["MANUAL_REQUEST_CREATED"] = "Tạo nhiệm vụ", ["IMPORT_COMMITTED"] = "Import nhiệm vụ", ["TASK_UPDATED"] = "Sửa nhiệm vụ",
        ["TASK_CANCELLED"] = "Huỷ nhiệm vụ", ["TASK_REDELIVERED"] = "Giao lại", ["MISSION_CARGO_RETURNED"] = "Trả hàng về điểm lấy",
        ["MISSION_DELIVERY_FAILED"] = "Giao không thành công", ["ROBOT_DELIVERY_FAILED"] = "Giao không thành công",
        ["PLAN_DRAFT_CREATED"] = "Lập lại kế hoạch", ["PLAN_AUTO_DRAFTED"] = "Tự soạn kế hoạch", ["PLAN_AUTO_DRAFT_SKIPPED"] = "Tự soạn kế hoạch",
        ["PLAN_REDRAFTED_ON_RELEASE"] = "Lập lại kế hoạch", ["PLAN_DRAFT_DISCARDED"] = "Bỏ kế hoạch", ["PLAN_RELEASED"] = "Phát lệnh",
        ["PLAN_TASK_PRIORITY_CHANGED"] = "Chỉnh kế hoạch", ["PLAN_TASK_REASSIGNED"] = "Chỉnh kế hoạch", ["PLAN_TRIP_REMOVED"] = "Chỉnh kế hoạch",
        ["PLAN_TASKS_WAITING"] = "Nhiệm vụ chờ robot", ["TRIP_DISPATCHED"] = "Robot nhận chuyến", ["DISPATCH_PAUSED"] = "Tạm dừng tự động", ["DISPATCH_RESUMED"] = "Bật lại tự động",
        ["TASK_HELD"] = "Giữ đơn lại", ["TASK_ROBOT_CHOSEN"] = "Chọn robot cho đơn", ["TASK_LEFT_TO_SYSTEM"] = "Để hệ thống chọn robot", ["TASK_LATE_EXPECTED"] = "Sắp trễ giờ hẹn", ["TRIP_COMPLETED"] = "Hoàn thành chuyến",
        ["TRIP_LEFT_PARTIAL"] = "Xử lý sự cố", ["TRIP_RETURN_ADDED"] = "Trả hàng về điểm lấy", ["TRIP_DEPARTED_WITHOUT_BUTTON"] = "Robot tự đi tiếp",
        ["SCHEDULE_CREATED"] = "Tạo lịch", ["SCHEDULE_UPDATED"] = "Sửa lịch", ["SCHEDULE_DELETED"] = "Xoá lịch", ["SCHEDULE_STATUS_CHANGED"] = "Bật / tắt lịch", ["SCHEDULE_ENABLED"] = "Bật lịch", ["SCHEDULE_DISABLED"] = "Tắt lịch",
        ["SCHEDULE_RUN_REQUESTED"] = "Chạy lịch định kỳ", ["SCHEDULE_RUN_CREATED"] = "Chạy lịch định kỳ", ["SCHEDULE_RUN_MISSION_CREATED"] = "Chạy lịch định kỳ",
        ["SCHEDULE_RUN_LATE"] = "Lịch chờ robot quá lâu",
        ["INCIDENT_RAISED"] = "Sự cố", ["INCIDENT_ALERT"] = "Cảnh báo", ["INCIDENT_SELF_FIXING"] = "Robot tự xử lý", ["INCIDENT_SELF_FIXED"] = "Robot tự xử lý",
        ["INCIDENT_HUMAN_SENT"] = "Cử Operator xử lý sự cố", ["INCIDENT_RESOLVED"] = "Xử lý sự cố", ["INCIDENT_CLOSED"] = "Đóng sự cố",
        ["CHARGING_SESSION_QUEUED"] = "Gửi đi sạc", ["CHARGING_SESSION_STARTED"] = "Bắt đầu sạc", ["CHARGING_SESSION_COMPLETED"] = "Sạc xong",
        ["CHARGING_SESSION_INTERRUPTED"] = "Ngắt sạc", ["MQTT_COMMAND_FAILED"] = "Lệnh robot lỗi", ["MQTT_COMMAND_UNCONFIRMED"] = "Lệnh robot chưa xác nhận",
        ["DEV_SCENARIO_RUN"] = "Giả lập tình huống",
        ["TRIP_STARTED"] = "Robot nhận chuyến", ["TRIP_PICKED_UP"] = "Robot lấy hàng", ["TRIP_ARRIVED"] = "Robot tới điểm giao",
        ["TRIP_STOP_COMPLETED"] = "Xong một điểm dừng", ["TRIP_STOPS_COMPLETED"] = "Robot xong chuyến, về trạm", ["TRIP_ROBOT_READY"] = "Robot về trạm",
        ["MISSION_DELIVERED"] = "Cảm biến xác nhận giao hàng", ["MISSION_COMPLETED"] = "Hoàn thành nhiệm vụ", ["MISSION_CREATED"] = "Tạo nhiệm vụ",
        ["MISSION_REPEATED_FAILURE"] = "Giao không thành công", ["ROBOT_ROUTE_STARTED"] = "Robot nhận chuyến", ["ROBOT_ROUTE_COMPLETED"] = "Robot xong chuyến, về trạm",
        ["ROBOT_PICKUP_COMPLETED"] = "Robot lấy hàng", ["ROBOT_CONNECTED"] = "Robot kết nối",
        ["ROBOT_DISCONNECTED"] = "Mất tín hiệu", ["ROBOT_RECONNECTED"] = "Kết nối lại",
        ["ROBOT_STOP_QUEUED"] = "Dừng khẩn robot", ["ROBOT_RESUME_QUEUED"] = "Cho robot chạy tiếp",
        ["ROBOT_NOT_RECEIVED"] = "Khoa chưa lấy hàng", ["ROBOT_DELIVERY_FAILED"] = "Hết giờ chờ khoa lấy hàng",
        ["ROBOT_PICKUP_SHORT"] = "Điểm lấy chưa đủ hàng", ["ROBOT_PICKUP_FAILED"] = "Hết giờ chờ ở điểm lấy",
        ["ROBOT_BATTERY_LOW"] = "Pin yếu", ["ROBOT_BATTERY_CRITICAL"] = "Hết pin giữa đường", ["ROBOT_RECOVERED"] = "Robot tự xử lý xong",
        // Codes of the demo lines of the Seeder.
        ["SYSTEM_STARTED"] = "Khởi động", ["LOGIN"] = "Đăng nhập", ["INCIDENT_DETECTED"] = "Sự cố", ["INCIDENT_AUTO_RESOLVED"] = "Đóng sự cố",
        ["PLAN_PRIORITY_CHANGED"] = "Chỉnh kế hoạch", ["CONFIGURATION_UPDATED"] = "Sửa cấu hình"
    };

    public static string Label(string action) => Labels.TryGetValue(action, out var label) ? label
        : action.StartsWith("ROBOT_", StringComparison.Ordinal) ? $"Robot báo {action[6..]}" : action;

    /// <summary>Codes behind a label; a code without a label stands for itself.</summary>
    public static IReadOnlyList<string> CodesOf(string label)
    {
        var codes = Labels.Where(pair => pair.Value == label).Select(pair => pair.Key).ToList();
        if (label.StartsWith("Robot báo ", StringComparison.Ordinal)) codes.Add("ROBOT_" + label[10..]);
        if (codes.Count == 0) codes.Add(label);
        return codes;
    }

    public static IReadOnlyList<string> CodesContaining(string text) =>
        Labels.Where(pair => pair.Value.Contains(text, StringComparison.CurrentCultureIgnoreCase)).Select(pair => pair.Key).ToList();

    public static FrontendLogsResponse ToFrontendLogs(this IReadOnlyList<ActivityLogEntryResponse> items, int page, int pageSize, int total,
        ActivityLogFacets facets, DateTime now) => new(items.Select(item => item.ToFrontendLog(now)).ToList(), page, pageSize, total,
        facets.Actors.Select(name => name ?? SystemName).Distinct().ToList(),
        facets.Actions.Select(Label).Distinct().Order(StringComparer.Ordinal).ToList());

    public static FrontendLog ToFrontendLog(this ActivityLogEntryResponse entry, DateTime now)
    {
        var act = Label(entry.Action);
        return new(entry.Id, VietnamTime.When(entry.Timestamp, now), VietnamTime.Local(entry.Timestamp).ToString("yyyy'-'MM'-'dd HH':'mm':'ss"),
            entry.Actor?.FullName ?? SystemName, entry.Actor is { } actor ? Roles.GetValueOrDefault(actor.Role, actor.Role) : SystemName, act,
            entry.DisplayText is { } text ? text.StartsWith(act + ": ", StringComparison.Ordinal) ? text[(act.Length + 2)..] : text
            : entry.Target.StartsWith("AuthSession", StringComparison.Ordinal) && entry.Actor is { } user ? user.Username : Readable(entry.Target));
    }

    /// <summary>"Robot:MED-01;MED_CART;F2" → "MED-01 · MED_CART · F2", as the engine writes its objects.</summary>
    private static string Readable(string target)
    {
        var parts = target.Split(';').Select(part =>
        {
            var colon = part.IndexOf(':');
            if (colon < 0) return part;
            var value = part[(colon + 1)..];
            return part[..colon] == "Active" ? value.Equals("true", StringComparison.OrdinalIgnoreCase) ? "bật" : "tắt" : value;
        }).Where(part => part.Length > 0).ToList();
        return parts.Count > 0 ? string.Join(" · ", parts) : target.Split(':')[0];
    }

    /// <summary>CSV for Excel: UTF-8 with BOM, comma, CRLF, every text quoted; a cell that starts like a formula gets an apostrophe.</summary>
    public static byte[] ToCsv(IEnumerable<FrontendLog> logs)
    {
        var builder = new StringBuilder("Thời điểm,Người / hệ thống,Vai trò,Hành động,Đối tượng\r\n");
        foreach (var log in logs)
            builder.AppendJoin(',', log.At, Cell(log.Who), Cell(log.Role), Cell(log.Act), Cell(log.Obj)).Append("\r\n");
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(builder.ToString())).ToArray();
    }

    internal static string Cell(string value)
    {
        var text = value.Length > 0 && "=+-@".Contains(value[0]) ? "'" + value : value;
        return $"\"{text.Replace("\"", "\"\"")}\"";
    }
}
