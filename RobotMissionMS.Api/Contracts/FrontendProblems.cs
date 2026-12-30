using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Auth.Services;
using RobotMissionMS.Business.Features.Catalog.Services;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.ChargingStations.Services;
using RobotMissionMS.Business.Features.Floors.Services;
using RobotMissionMS.Business.Features.Locations.Services;
using RobotMissionMS.Business.Features.Maps.Services;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.Business.Features.Schedules.DTOs;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.Users.Services;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Error code (type) and Vietnamese sentence (detail) of a ProblemDetails, same words as the frontend mock.</summary>
public sealed record FrontendProblem(int Status, string Code, string Detail)
{
    /// <summary>Extra members of the ProblemDetails, for example the new draft that comes with PLAN_STALE.</summary>
    public IReadOnlyDictionary<string, object?>? Extensions { get; init; }

    private ProblemDetails ToDetails()
    {
        var details = new ProblemDetails { Type = Code, Status = Status, Detail = Detail };
        foreach (var (key, value) in Extensions ?? new Dictionary<string, object?>()) details.Extensions[key] = value;
        return details;
    }

    public ObjectResult ToResult() => new(ToDetails()) { StatusCode = Status, ContentTypes = { "application/problem+json" } };

    public Task WriteAsync(HttpContext context)
    {
        context.Response.StatusCode = Status;
        return context.Response.WriteAsJsonAsync(ToDetails(), options: null, contentType: "application/problem+json", context.RequestAborted);
    }
}

public static class FrontendProblems
{
    public static readonly FrontendProblem Unauthenticated = new(401, "UNAUTHENTICATED", "Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại.");
    public static readonly FrontendProblem AccountLocked = new(403, "ACCOUNT_LOCKED", "Tài khoản đã bị khoá. Liên hệ Administrator.");
    public static readonly FrontendProblem PasswordChangeRequired = new(403, "PASSWORD_CHANGE_REQUIRED", "Cần đổi mật khẩu trước khi dùng hệ thống.");
    public static readonly FrontendProblem InvalidCredentials = new(401, "INVALID_CREDENTIALS", "Sai tên đăng nhập hoặc mật khẩu");
    public static readonly FrontendProblem InvalidRefreshToken = new(401, "AUTH_INVALID_REFRESH_TOKEN", Unauthenticated.Detail);
    public static readonly FrontendProblem Validation = new(400, "VALIDATION", "Dữ liệu gửi lên không hợp lệ");
    public static readonly FrontendProblem TooManyRequests = new(429, "TOO_MANY_REQUESTS", "Gửi quá nhiều yêu cầu. Hãy thử lại sau ít phút.");
    public static readonly FrontendProblem ResetRequestNotOpen = new(404, "NOT_FOUND", "Yêu cầu không còn mở");

    public static readonly FrontendProblem InternalError = new(500, "INTERNAL_ERROR", "Máy chủ gặp lỗi. Hãy thử lại, nếu vẫn lỗi thì báo Administrator.");
    public static readonly FrontendProblem DatabaseUnavailable = new(503, "DATABASE_UNAVAILABLE", "Mất kết nối cơ sở dữ liệu. Hãy thử lại sau ít giây.");
    public static readonly FrontendProblem ConcurrentUpdate = new(409, "CONCURRENT_UPDATE", "Dữ liệu vừa được người khác thay đổi. Hãy tải lại rồi thử lại.");
    public static readonly FrontendProblem FloorNotFound = new(404, "NOT_FOUND", "Tầng này không còn tồn tại");
    public static readonly FrontendProblem MapNotPublished = new(404, "MAP_NOT_PUBLISHED", "Tầng này chưa có bản đồ được phát hành");
    public static readonly FrontendProblem FloorForbidden = new(403, "FLOOR_FORBIDDEN", "Dữ liệu này thuộc tầng khác với tầng bạn phụ trách");
    public static readonly FrontendProblem OperatorFloorNotConfigured = new(409, "OPERATOR_FLOOR_NOT_CONFIGURED", "Tài khoản Operator chưa được gán tầng hoặc tầng đã ngừng dùng");
    public static readonly FrontendProblem NotFound = new(404, "NOT_FOUND", "Không tìm thấy");
    public static readonly FrontendProblem RequestNotFound = new(404, "NOT_FOUND", "Không có yêu cầu này");
    public static readonly FrontendProblem BatchNotFound = new(404, "NOT_FOUND", "Không có lô điều phối này");
    public static readonly FrontendProblem TaskNotFound = new(404, "NOT_FOUND", "Nhiệm vụ không còn");
    public static readonly FrontendProblem HospitalFileNotFound = new(404, "NOT_FOUND", "File này không còn trong hộp thư");
    public static readonly FrontendProblem ImportNoFile = new(400, "IMPORT_NO_FILE", "Chưa chọn file");
    public static readonly FrontendProblem ImportNotFound = new(404, "IMPORT_NOT_FOUND", "Lô import này không còn (đã tạo nhiệm vụ hoặc đã bỏ)");

    public static readonly FrontendProblem ImportUnreadable = new(400, "IMPORT_UNREADABLE", "Không đọc được file Excel này. File có thể bị hỏng hoặc có mật khẩu.");
    public static readonly FrontendProblem ImportTooLarge = new(413, "IMPORT_TOO_LARGE", "File lớn hơn 10 MB. Hãy tách thành nhiều file.");
    public static readonly FrontendProblem ImportNoValidRows = new(400, "IMPORT_NO_VALID_ROWS", "Không còn dòng hợp lệ");
    public static readonly FrontendProblem ImportForbidden = new(403, "IMPORT_FORBIDDEN", "Lô import này do người khác tạo");
    public static readonly FrontendProblem HospitalFileImported = new(409, "HOSPITAL_FILE_ALREADY_IMPORTED", "File này đã được import");

    public static FrontendProblem ImportRowsImported(int rows) => new(409, "IMPORT_DUPLICATE",
        $"{rows} dòng giống hệt dòng đã nhập trước đó. Hãy chọn chỉ tạo dòng mới, hoặc tạo lại cả các dòng này nếu khoa cần thêm thật.");
    public static FrontendProblem ImportNotXlsx(string name) => new(400, "IMPORT_NOT_XLSX",
        $"RMMS chỉ nhận file Excel theo mẫu (.xlsx). “{name}” không phải file mẫu. Hãy dùng file mẫu tải từ RMMS, điền rồi gửi lại.");
    public static FrontendProblem ImportNoHeader(string sheet, IEnumerable<string> titles) => new(400, "IMPORT_NO_HEADER",
        $"Không thấy dòng tiêu đề của mẫu trong sheet “{sheet}”. Cần các cột: {string.Join(", ", titles)}.");
    public static FrontendProblem ImportMissingColumns(IEnumerable<string> titles) => new(400, "IMPORT_MISSING_COLUMNS",
        $"File thiếu cột: {string.Join(", ", titles)}. Hãy dùng đúng file mẫu.");
    public static FrontendProblem ImportTooManyRows(int limit) => new(400, "IMPORT_TOO_MANY_ROWS", $"File có hơn {limit} dòng. Hãy tách thành nhiều file.");

    public static FrontendProblem InvalidRequestRow(string error) => new(400, "VALIDATION", error);

    public static FrontendProblem Forbidden(string? role) =>
        new(403, "FORBIDDEN", $"{role ?? "Tài khoản"} không có quyền thực hiện thao tác này (BR-30).");

    public static FrontendProblem From(LoginError error) => error switch
    {
        LoginError.InvalidCredentials => InvalidCredentials,
        LoginError.AccountInactive => AccountLocked,
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static FrontendProblem From(RefreshError error) => error switch
    {
        RefreshError.InvalidRequest => Validation,
        RefreshError.InvalidRefreshToken => InvalidRefreshToken,
        RefreshError.AccountInactive => AccountLocked,
        RefreshError.PasswordChangeRequired => PasswordChangeRequired,
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static FrontendProblem From(ChangePasswordError error) => error switch
    {
        ChangePasswordError.InvalidRequest => Validation,
        ChangePasswordError.UserNotFound => Unauthenticated,
        ChangePasswordError.WrongCurrentPassword => new(400, "WRONG_CURRENT_PASSWORD", "Mật khẩu hiện tại không đúng"),
        ChangePasswordError.NewPasswordRequired => new(400, "WEAK_PASSWORD", "Nhập mật khẩu mới"),
        ChangePasswordError.TooShort => new(400, "WEAK_PASSWORD", "Mật khẩu mới cần ít nhất 8 ký tự"),
        ChangePasswordError.NeedsLetterAndDigit => new(400, "WEAK_PASSWORD", "Mật khẩu mới cần có cả chữ và số"),
        ChangePasswordError.PasswordSameAsOld => new(400, "PASSWORD_SAME_AS_OLD", "Mật khẩu mới phải khác mật khẩu đang dùng"),
        ChangePasswordError.SameAsUsername => new(400, "WEAK_PASSWORD", "Mật khẩu không được trùng tên đăng nhập"),
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static FrontendProblem From(UserError error) => error switch
    {
        UserError.InvalidRequest => Validation,
        UserError.NotFound => new(404, "NOT_FOUND", "Tài khoản không còn tồn tại"),
        UserError.NameRequired => new(400, "VALIDATION", "Nhập họ tên"),
        UserError.RoleInvalid => new(400, "VALIDATION", "Vai trò không hợp lệ"),
        UserError.SingleAdmin => new(400, "ADMIN_FIXED", "Hệ thống chỉ có một tài khoản Administrator cố định"),
        UserError.UsernameInvalid => new(400, "VALIDATION", "Tên đăng nhập gồm 3 đến 32 ký tự: chữ, số, dấu chấm, gạch dưới hoặc gạch ngang"),
        UserError.UsernameTaken => new(409, "USERNAME_TAKEN", "Tên đăng nhập đã tồn tại"),
        UserError.FloorRequired => new(400, "VALIDATION", "Chọn tầng phụ trách cho Operator"),
        UserError.SelfRole => new(400, "SELF_ROLE", "Không tự đổi vai trò của tài khoản đang đăng nhập"),
        UserError.ProtectedAdminRole => new(400, "ADMIN_FIXED", "Không đổi vai trò của tài khoản Administrator cố định"),
        UserError.SelfLock => new(400, "SELF_LOCK", "Không thể khoá tài khoản đang đăng nhập"),
        UserError.ProtectedAdminLock => new(400, "ADMIN_FIXED", "Không khoá được tài khoản Administrator cố định"),
        UserError.ProtectedDelete => new(400, "ADMIN_FIXED", "Không thể xoá tài khoản này"),
        UserError.UseChangePassword => new(400, "USE_CHANGE_PASSWORD", "Dùng “Đổi mật khẩu” cho tài khoản của bạn"),
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static readonly FrontendProblem PlanNotFound = new(404, "PLAN_NOT_FOUND", "Chưa có kế hoạch nháp");
    public static readonly FrontendProblem PlanChanged = new(409, "PLAN_CHANGED", "Kế hoạch vừa thay đổi sau khi bạn mở. Hãy xem lại bản mới rồi bấm lại.");
    public static readonly FrontendProblem PlanStale = new(409, "PLAN_STALE", "Có robot không còn sẵn sàng. Hệ thống đã lập lại kế hoạch, hãy xem lại trước khi phát lệnh.");

    public static FrontendProblem From(PlanReadError error) => error switch
    {
        PlanReadError.InvalidQuery => Validation,
        PlanReadError.NotFound => NotFound,
        PlanReadError.FloorForbidden => FloorForbidden,
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    /// <summary>Codes and sentences of plans.js and moveTask() of engine.js. A wrong robot type is told together with BR-10, as in the mock.</summary>
    public static FrontendProblem From(PlanCommandResult result) => result.Error switch
    {
        PlanCommandError.InvalidRequest => Validation,
        PlanCommandError.FloorNotFound => FloorNotFound,
        PlanCommandError.FloorInactive => new(409, "FLOOR_INACTIVE", "Tầng này đang ngừng hoạt động"),
        PlanCommandError.QueueConfigurationInvalid => new(409, "CONFIG_INVALID", "Cấu hình điều phối chưa đủ. Báo Administrator kiểm tra màn Luật hệ thống."),
        PlanCommandError.NoCurrentPlan => PlanNotFound,
        PlanCommandError.TaskNotFound => TaskNotFound,
        PlanCommandError.TripNotFound => new(404, "NOT_FOUND", "Chuyến này không còn trong kế hoạch"),
        PlanCommandError.PriorityInvalid => new(400, "VALIDATION", "Ưu tiên không hợp lệ"),
        PlanCommandError.NoPendingTasks => new(409, "NO_PENDING_TASKS", "Không có nhiệm vụ chờ điều phối"),
        PlanCommandError.RobotNotInPlan => new(409, "PLAN_ROBOT_NOT_IN_PLAN", $"{result.RobotCode} không có trong kế hoạch này"),
        PlanCommandError.SlotFull => new(409, "BR-11_SLOT_FULL", $"{result.RobotCode} đã đầy {result.Slots} ngăn (BR-11)"),
        PlanCommandError.PickupMismatch => new(409, "BR-10_PICKUP_MISMATCH", $"{result.RobotCode} đang chở hàng từ điểm lấy khác (BR-10) hoặc sai loại robot (BR-13)"),
        PlanCommandError.BatteryShort => new(409, "BR-12_BATTERY_SHORT",
            $"{result.RobotCode} còn {result.Battery}% pin, chuyến này cần ít nhất {result.BatteryNeeded}% để giao hết và về tới trạm (BR-12)"),
        PlanCommandError.MapNotPublished => MapNotPublished,
        PlanCommandError.VersionConflict => PlanChanged,
        PlanCommandError.PlanStale => PlanStale,
        PlanCommandError.NoAssignedTasks => new(409, "PLAN_EMPTY", "Kế hoạch chưa có chuyến nào"),
        PlanCommandError.FloorMaintenance => FloorMaintenance,
        PlanCommandError.PlanningPaused => FloorMaintenance with { Detail = "Tầng đang bảo trì, chưa lập kế hoạch được. Nhiệm vụ vẫn nằm ở Hàng chờ." },
        PlanCommandError.NoRoute => NoRoute,
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    /// <summary>Sending a robot to charge (A11).</summary>
    public static FrontendProblem From(ScheduleError error) => error switch
    {
        ScheduleError.TypeRequired => new(400, "SCHEDULES_INVALID_REQUEST", "Chọn loại nhiệm vụ chạy theo lịch"),
        ScheduleError.FloorRequired => new(400, "SCHEDULES_INVALID_REQUEST", "Chọn tầng"),
        ScheduleError.TimeRequired => new(400, "SCHEDULES_INVALID_REQUEST", "Chọn giờ chạy"),
        ScheduleError.DaysInvalid => new(400, "SCHEDULES_INVALID_REQUEST", "Ngày lặp lại là thứ trong tuần, từ 1 (thứ Hai) tới 7 (Chủ nhật), không trùng"),
        ScheduleError.StopsInvalid => new(400, "SCHEDULES_INVALID_REQUEST", "Điểm đi qua phải là vị trí đang dùng của tầng này"),
        ScheduleError.NotFound => new(404, "SCHEDULES_NOT_FOUND", "Không tìm thấy lịch định kỳ"),
        ScheduleError.FloorForbidden => FloorForbidden,
        ScheduleError.RunInProgress => new(409, "SCHEDULES_RUN_IN_PROGRESS", "Lịch đang có lượt chờ robot, chưa chạy thêm được"),
        ScheduleError.HasOpenRun => new(409, "SCHEDULES_HAS_OPEN_RUN", "Lịch đang có lượt chờ robot, chưa xoá được"),
        _ => throw new ArgumentOutOfRangeException(nameof(error), error, null)
    };

    public static FrontendProblem From(ChargingSessionCommandError error) => error switch
    {
        ChargingSessionCommandError.RobotNotFound => new(404, "NOT_FOUND", "Không tìm thấy robot"),
        ChargingSessionCommandError.RobotHasNoHomeStation => new(409, "ROBOT_HOME_CHARGING_STATION_NOT_CONFIGURED", "Robot chưa có trạm sạc nhà"),
        ChargingSessionCommandError.RobotNotAvailable => new(409, "ROBOTS_NOT_AVAILABLE", "Chỉ gửi đi sạc được robot đang sẵn sàng"),
        ChargingSessionCommandError.ActiveSessionExists => new(409, "ROBOT_CHARGING_SESSION_IN_PROGRESS", "Robot đang có lượt sạc"),
        ChargingSessionCommandError.StationNotFound or ChargingSessionCommandError.FloorMismatch or ChargingSessionCommandError.StationUnavailable
            or ChargingSessionCommandError.StationAtCapacity => new(409, "CHARGING_STATION_UNAVAILABLE", "Trạm sạc của robot đang không dùng được"),
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static FrontendProblem From(TaskReadError error) => error switch
    {
        TaskReadError.InvalidQuery => Validation,
        TaskReadError.NotFound => TaskNotFound,
        TaskReadError.FloorForbidden => FloorForbidden,
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static FrontendProblem From(TaskCommandResult result) => result.Error switch
    {
        TaskCommandError.NotFound => TaskNotFound,
        TaskCommandError.FloorForbidden => FloorForbidden,
        TaskCommandError.NotPending => new(409, "TASK_NOT_PENDING", "Nhiệm vụ đã phát lệnh, không sửa được (C4)"),
        TaskCommandError.NotCancellable => new(409, "TASK_NOT_CANCELLABLE", "Không huỷ được nhiệm vụ này (C4)"),
        TaskCommandError.NotFailed => new(409, "TASK_NOT_FAILED", "Chỉ giao lại được đơn giao không thành công"),
        TaskCommandError.CargoOnRobot => new(409, "CARGO_ON_ROBOT", "Hàng còn trên robot, chờ robot mang về điểm lấy"),
        TaskCommandError.QuantityInvalid => new(400, "VALIDATION",
            $"Số lượng từ 1 đến {result.MaxQuantity} {result.Unit} (một ngăn). Cần nhiều hơn thì tạo thêm nhiệm vụ."),
        TaskCommandError.PriorityInvalid => new(400, "VALIDATION", "Ưu tiên không hợp lệ"),
        TaskCommandError.DeadlineInvalid => new(400, "VALIDATION", "Hạn giao phải có dạng HH:MM"),
        TaskCommandError.DeadlinePassed => new(400, "VALIDATION", "Hạn giao đã qua"),
        TaskCommandError.NoteTooLong => new(400, "VALIDATION", $"Ghi chú tối đa {RequestRowRules.MaxNoteLength} ký tự"),
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    public static readonly FrontendProblem IncidentNotFound = new(404, "NOT_FOUND", "Không có sự cố này");

    // POST /incidents/{id}/actions: every wrong step is ACTION_NOT_ALLOWED (docs/02 section 9) with the sentence of the mock.
    public static FrontendProblem From(IncidentCommandError error) => error switch
    {
        IncidentCommandError.InvalidRequest => Validation,
        IncidentCommandError.NotFound => IncidentNotFound,
        IncidentCommandError.FloorForbidden => FloorForbidden,
        IncidentCommandError.Closed => new(409, "ACTION_NOT_ALLOWED", "Sự cố này đã được xử lý"),
        IncidentCommandError.NotHumanPhase => new(409, "ACTION_NOT_ALLOWED", "Sự cố không ở bước giao tay"),
        IncidentCommandError.NotDecidePhase => new(409, "ACTION_NOT_ALLOWED", "Sự cố này không chờ Operator quyết định"),
        IncidentCommandError.ActionNotAllowed => new(409, "ACTION_NOT_ALLOWED", "Cách xử lý không hợp lệ cho sự cố này"),
        IncidentCommandError.AssigneeRequired => new(400, "VALIDATION", "Chọn Operator được cử"),
        IncidentCommandError.AssigneeOtherFloor => new(400, "VALIDATION", "Chỉ cử được Operator cùng tầng với sự cố"),
        IncidentCommandError.NoSpareRobot => new(409, "NO_SPARE_ROBOT", "Không có robot cùng loại đang rảnh và đủ pin"),
        IncidentCommandError.CargoRequired => new(400, "VALIDATION", "Hệ thống không có tin mới từ robot: chọn hàng đang ở đâu trước khi xử lý như robot hỏng"),
        IncidentCommandError.RobotNotFound => new(404, "NOT_FOUND", "Không có robot này"),
        IncidentCommandError.RobotOffline => new(409, "ROBOTS_OFFLINE", "Robot đang mất kết nối nên chưa nhận được lệnh chạy tiếp"),
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static FrontendProblem RequestDuplicate(SimilarRequest similar) => new(409, "REQUEST_DUPLICATE",
        $"Đơn giống hệt vừa được tạo lúc {VietnamTime.Clock(similar.CreatedAt)} ({similar.RequestCode}). Nếu khoa cần thêm thật thì bấm “Vẫn tạo đơn mới”.");

    public static readonly FrontendProblem FloorMaintenance = new(409, "FLOOR_MAINTENANCE", "Tầng đang bảo trì, chưa phát chuyến mới");
    public static readonly FrontendProblem NoRoute = new(409, "MAP_NO_ROUTE", "Không còn đường tới một điểm dừng vì có đoạn đường đang khoá. Hãy lập lại kế hoạch.");

    /// <summary>saveFloor(), floorDelDo() and the background upload of engine.js.</summary>
    public static FrontendProblem From<T>(FloorWriteResult<T> result) where T : class => result.Error switch
    {
        FloorError.InvalidRequest => Validation,
        FloorError.NotFound => new(404, "NOT_FOUND", "Tầng không còn tồn tại"),
        FloorError.NameRequired => new(400, "VALIDATION", "Nhập tên tầng"),
        FloorError.NameTaken => new(409, "FLOOR_DUPLICATE_NAME", "Đã có tầng trùng tên"),
        FloorError.CodeInvalid => new(400, "VALIDATION", "Mã tầng gồm 1 đến 8 ký tự: chữ, số, gạch dưới hoặc gạch ngang (VD: F4)"),
        FloorError.CodeTaken => new(409, "FLOOR_DUPLICATE_CODE", "Mã tầng đã tồn tại"),
        FloorError.CopySourceNotFound => new(404, "NOT_FOUND", "Tầng dùng để sao chép không còn tồn tại"),
        FloorError.MapNotPublished => new(409, "MAP_NOT_PUBLISHED", "Tầng này chưa có bản đồ được phát hành"),
        FloorError.BackgroundNotImage => new(400, "VALIDATION", "Chỉ nhận file ảnh (PNG, JPG, SVG)"),
        FloorError.BackgroundTooLarge => new(413, "PAYLOAD_TOO_LARGE", "Ảnh lớn hơn 2 MB. Hãy giảm kích thước rồi tải lại."),
        FloorError.InUse => new(409, "FLOOR_IN_USE", "Không thể xoá tầng này") { Extensions = new Dictionary<string, object?> { ["references"] = result.Blockers } },
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    public static FrontendProblem From<T>(MapResult<T> result) where T : class => result.Error switch
    {
        MapError.InvalidRequest => Validation,
        MapError.FloorNotFound => FloorNotFound,
        MapError.InvalidMap => MapInvalid(result.Details),
        MapError.VersionNotFound => new(404, "NOT_FOUND", "Không có phiên bản bản đồ này"),
        MapError.VersionNotDraft => new(409, "MAP_VERSION_NOT_DRAFT", "Chỉ phát hành được bản nháp"),
        MapError.NodesInUse => new(409, "MAP_NODE_IN_USE", $"Bản đồ mới thiếu điểm của vị trí đang dùng: {string.Join(", ", result.Details)}")
            { Extensions = new Dictionary<string, object?> { ["references"] = result.Details } },
        MapError.WorldMismatch => new(409, "MAP_WORLD_MISMATCH",
            $"Bản đồ mới dời {string.Join(", ", result.Details)} khỏi chỗ cũ, robot Webots sẽ đi lệch. Giữ nguyên toạ độ các điểm đã có rồi tải lại.")
            { Extensions = new Dictionary<string, object?> { ["references"] = result.Details } },
        MapError.MaintenanceRequired => new(409, "MAP_NEEDS_MAINTENANCE", result.Details is ["0"]
            ? "Tầng đang nhận chuyến mới nên chưa phát hành được. Bấm “Bảo trì tầng” rồi phát hành lại."
            : $"Tầng đang có {result.Details[0]} chuyến chạy nên chưa phát hành được. Bấm “Bảo trì tầng”, chờ các chuyến này xong rồi phát hành."),
        MapError.TripsRunning => new(409, "MAP_NEEDS_MAINTENANCE",
            $"Còn {result.Details[0]} chuyến đang chạy trên tầng. Chờ các chuyến này xong rồi phát hành."),
        MapError.EdgeNotFound => new(404, "NOT_FOUND", "Không có đoạn đường này trên bản đồ đang dùng"),
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    public static FrontendProblem MapInvalid(IReadOnlyList<string> errors) => new(400, "MAP_INVALID",
        errors.Count == 0 ? "File bản đồ chưa hợp lệ" : $"File bản đồ chưa hợp lệ: {errors[0]}{(errors.Count > 1 ? $" (và {errors.Count - 1} lỗi khác)" : string.Empty)}")
        { Extensions = new Dictionary<string, object?> { ["errors"] = errors } };

    public static readonly FrontendProblem CoordinatesOutOfMap = new(400, "VALIDATION", "Toạ độ phải nằm trong khung bản đồ: x từ 0 đến 1000, y từ 0 đến 440");

    /// <summary>saveLoc(), locDelDo() of engine.js; ports is the number asked for, for PortsBelowCharging.</summary>
    public static FrontendProblem From<T>(LocationWriteResult<T> result, int? ports = null) where T : class => result.Error switch
    {
        LocationError.InvalidRequest => Validation,
        LocationError.NotFound => new(404, "NOT_FOUND", "Vị trí không còn tồn tại"),
        LocationError.AmbiguousCode => new(409, "LOCATION_AMBIGUOUS_CODE", "Mã vị trí có ở nhiều tầng, hãy báo Administrator"),
        LocationError.NameRequired => new(400, "VALIDATION", "Nhập tên vị trí"),
        LocationError.NameTaken => new(409, "LOCATION_DUPLICATE_NAME", "Tầng này đã có vị trí trùng tên"),
        LocationError.CodeInvalid => new(400, "VALIDATION", "Mã gồm 2 đến 24 ký tự: chữ, số, gạch dưới hoặc gạch ngang"),
        LocationError.CodeTaken => new(409, "LOCATION_DUPLICATE_CODE", "Mã vị trí đã tồn tại"),
        LocationError.KindInvalid => new(400, "VALIDATION", "Loại vị trí không hợp lệ"),
        LocationError.FloorNotFound => FloorNotFound,
        LocationError.FloorInactive => new(409, "FLOOR_INACTIVE", "Tầng này đang ngừng hoạt động"),
        LocationError.FloorChangeNotAllowed => new(409, "VALIDATION", "Không chuyển vị trí sang tầng khác được"),
        LocationError.MapNotPublished => new(409, "MAP_NOT_PUBLISHED", "Tầng này chưa có bản đồ được phát hành"),
        LocationError.MapNodeNotFound => new(400, "MAP_NODE_NOT_FOUND", "Không có điểm này trên bản đồ đang dùng"),
        LocationError.NoFreeNode => new(400, "MAP_NODE_NOT_FOUND", "Chưa có điểm dừng trên bản đồ ở chỗ này; tải bản đồ có điểm này trước"),
        LocationError.PortsInvalid => new(400, "VALIDATION", "Số cổng sạc phải từ 1 đến 8"),
        LocationError.PortsBelowCharging => new(409, "CHARGING_STATIONS_CAPACITY_IN_USE", $"Đang có {result.Busy} robot sạc tại đây, không giảm xuống {ports} cổng được"),
        LocationError.KindInUse => new(409, "LOCATION_IN_USE", $"Đang được dùng ({string.Join("; ", result.Details)}) nên chưa đổi loại được")
            { Extensions = new Dictionary<string, object?> { ["references"] = result.Details } },
        LocationError.InUse when result.Usage is { } usage => new(409, "LOCATION_IN_USE", "Vị trí đang được dùng, chưa tắt được")
            { Extensions = new Dictionary<string, object?> { ["references"] = usage.PendingMissionCodes.Concat(usage.ActiveScheduleNames).ToList(),
                ["activeChargingSessions"] = usage.ActiveChargingSessions } },
        LocationError.InUse => new(409, "LOCATION_IN_USE", "Vị trí đang được dùng, chưa xoá được")
            { Extensions = new Dictionary<string, object?> { ["references"] = result.Details } },
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    public static readonly FrontendProblem RobotNotFound = new(404, "ROBOTS_NOT_FOUND", "Robot không còn trong đội");

    /// <summary>saveRobot, suspendRobot, resumeRobot, retireRobot, rCharge, rMaint, rBack and saveRtype of engine.js.</summary>
    public static FrontendProblem From<T>(RobotWriteResult<T> result) where T : class
    {
        var a = result.Args;
        string Arg(int index) => index < a.Count ? a[index] : string.Empty;
        return result.Error switch
        {
            RobotError.InvalidRequest => Validation,
            RobotError.NotFound => RobotNotFound,
            RobotError.TypeNotFound => new(404, "ROBOT_TYPES_NOT_FOUND", "Loại robot không còn tồn tại"),
            RobotError.FloorNotFound => FloorNotFound,
            RobotError.CodeInvalid => new(400, "VALIDATION", "Mã robot gồm 2 đến 20 ký tự: chữ, số, gạch ngang (VD: MED-04)"),
            RobotError.CodeTaken => new(409, "ROBOTS_DUPLICATE_CODE", "Mã robot đã tồn tại"),
            RobotError.CodeRetired => new(409, "ROBOTS_CODE_RETIRED", "Mã này thuộc một robot đã ngừng dùng. Mở bảng “Robot đã ngừng dùng” rồi bấm “Dùng lại”."),
            RobotError.HomeInvalid => new(400, "ROBOTS_HOME_INVALID", $"Chọn điểm “{Arg(0)}” của tầng {Arg(1)}"),
            RobotError.NoteTooLong => new(400, "VALIDATION", $"Ghi chú tối đa {RobotAdminService.NoteMaxLength} ký tự"),
            RobotError.HasHistory => new(409, "ROBOTS_HAS_HISTORY",
                "Robot đã có lịch sử vận hành nên không đổi loại và tầng (BR-29). Cần robot ở tầng khác thì đăng ký robot mới, mã khác."),
            RobotError.InUse => new(409, "ROBOTS_IN_USE", $"Chưa ngừng dùng được {Arg(0)}: {string.Join(", ", a.Skip(1))}")
                { Extensions = new Dictionary<string, object?> { ["references"] = a.Skip(1).ToList() } },
            RobotError.NotRetired => new(409, "ROBOTS_NOT_RETIRED", $"{Arg(0)} vẫn đang ở trong đội"),
            RobotError.FloorRetired => new(409, "ROBOTS_FLOOR_DELETED", $"Tầng {Arg(0)} đã bị xoá nên không dùng lại được {Arg(1)}"),
            RobotError.NoHomeLeft => new(409, "ROBOTS_HOME_MISSING", $"Tầng {Arg(0)} không còn điểm “{Arg(1)}”. Thêm điểm đó ở màn Vị trí & điểm dừng rồi bấm “Dùng lại” {Arg(2)}."),
            RobotError.OpenIncident => new(409, "ROBOTS_OPEN_INCIDENT", $"{Arg(0)} đang có sự cố chưa xử lý. Operator cần xử lý trước khi tạm ngưng."),
            RobotError.AlreadySuspended => new(409, "ROBOTS_ALREADY_SUSPENDED", $"{Arg(0)} đang tạm ngưng"),
            RobotError.InMaintenanceSuspend => new(409, "ROBOTS_IN_MAINTENANCE", $"{Arg(0)} đang bảo trì. Operator đưa về hoạt động trước khi tạm ngưng."),
            RobotError.NotSuspended => new(409, "ROBOTS_NOT_SUSPENDED", $"{Arg(0)} không ở trạng thái tạm ngưng"),
            RobotError.Suspended => new(409, "ROBOTS_SUSPENDED", $"{Arg(0)} đang tạm ngưng"),
            RobotError.SuspendedBack => new(409, "ROBOTS_SUSPENDED", $"{Arg(0)} đang tạm ngưng, Administrator kích hoạt lại trước"),
            RobotError.OnTrip => new(409, "ROBOTS_ON_ACTIVE_TRIP", $"{Arg(0)} đang có chuyến. Xử lý qua sự cố để không mất nhiệm vụ."),
            RobotError.AlreadyInMaintenance => new(409, "ROBOTS_ALREADY_IN_MAINTENANCE", $"{Arg(0)} đang bảo trì"),
            RobotError.NotInMaintenance => new(409, "ROBOTS_NOT_IN_MAINTENANCE", $"{Arg(0)} không ở trạng thái bảo trì hoặc báo lỗi"),
            RobotError.Offline => new(409, "ROBOTS_OFFLINE", $"{Arg(0)} đang mất kết nối"),
            RobotError.Waiting => new(409, "ROBOTS_WAITING", $"{Arg(0)} chưa gửi trạng thái đầu tiên"),
            RobotError.TypeNameRequired => new(400, "VALIDATION", "Nhập tên loại robot"),
            RobotError.TypeHomeRequired => new(400, "VALIDATION", "Nhập tên nơi robot về nghỉ và sạc"),
            RobotError.TypeNameTaken => new(409, "ROBOT_TYPES_DUPLICATE_NAME", "Đã có loại robot trùng tên"),
            RobotError.TypeSpeedInvalid => new(400, "VALIDATION", "Tốc độ phải từ 0,1 đến 3 m/s"),
            RobotError.TypeSlotsInvalid => new(400, "VALIDATION", "Số ngăn phải là số nguyên từ 1 đến 12"),
            RobotError.TypeSlotsInUse => new(409, "ROBOT_TYPES_SLOTS_IN_USE", $"{Arg(0)} đang chở hàng ở {Arg(1)} ngăn, lớn hơn {Arg(2)} ngăn. Đợi chuyến xong rồi giảm."),
            RobotError.TypePlanOverSlots => new(409, "ROBOT_TYPES_SLOTS_IN_USE", "Kế hoạch đang chờ phát lệnh có chuyến vượt số ngăn mới. Phát lệnh hoặc lập lại kế hoạch trước."),
            RobotError.TypePayloadInvalid => new(400, "VALIDATION", "Tải trọng phải từ 1 đến 200"),
            RobotError.TypeSlotKgInvalid => new(400, "VALIDATION", "Tải mỗi ngăn phải từ 0,5 đến 50 kg"),
            RobotError.TypePayloadExceeded => new(400, "ROBOT_TYPES_PAYLOAD_EXCEEDED",
                $"{Arg(0)} ngăn × {Arg(1)} kg = {Arg(2)} kg, vượt tải trọng {Arg(3)} kg. Tăng tải trọng, giảm số ngăn hoặc giảm tải mỗi ngăn."),
            RobotError.TypeItemOverSlot => new(409, "ROBOT_TYPES_ITEM_OVER_SLOT",
                $"{Arg(0)}: {Arg(1)} {Arg(2)} × {Arg(3)} = {Arg(4)}, vượt {Arg(5)} kg mỗi ngăn. Giảm sức chứa của mặt hàng trước."),
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
    }

    /// <summary>saveItem, saveMtype, mtypeToggle and saveCfg of engine.js, same words as the mock.</summary>
    public static FrontendProblem From<T>(CatalogWriteResult<T> result) where T : class
    {
        var a = result.Args;
        string Arg(int index) => index < a.Count ? a[index] : string.Empty;
        return result.Error switch
        {
            CatalogError.InvalidRequest => Validation,
            CatalogError.ItemNotFound => new(404, "ITEMS_NOT_FOUND", "Mặt hàng không còn tồn tại"),
            CatalogError.ItemCodeInvalid => new(400, "VALIDATION", "Mã mặt hàng gồm 2 đến 20 ký tự: chữ, số, gạch dưới hoặc gạch ngang (VD: TH-PARA)"),
            CatalogError.ItemCodeTaken => new(409, "ITEMS_DUPLICATE_CODE", "Mã mặt hàng đã tồn tại"),
            CatalogError.ItemTypeInvalid => new(400, "VALIDATION", "Chọn loại nhiệm vụ nhập theo lô"),
            CatalogError.ItemNameRequired => new(400, "VALIDATION", "Nhập tên mặt hàng"),
            CatalogError.ItemUnitRequired => new(400, "VALIDATION", "Nhập đơn vị tính"),
            CatalogError.ItemNameTaken => new(409, "ITEMS_DUPLICATE_NAME", "Đã có mặt hàng trùng tên"),
            CatalogError.ItemKgInvalid => new(400, "VALIDATION", "Khối lượng một đơn vị phải lớn hơn 0 và không quá 30 kg"),
            CatalogError.ItemCapInvalid => new(400, "ITEMS_CAPACITY_INVALID", "Số lượng tối đa mỗi ngăn là số nguyên từ 1 đến 500"),
            CatalogError.ItemOverSlot => new(400, "ITEMS_OVER_SLOT",
                $"{Arg(0)} {Arg(1)} × {Arg(2)} = {Arg(3)}, vượt {Arg(4)} kg mỗi ngăn của {Arg(5)}. Giảm tối đa mỗi ngăn xuống {Arg(6)}."),
            CatalogError.TypeNotFound => new(404, "MISSION_TYPES_NOT_FOUND", "Loại nhiệm vụ không còn tồn tại"),
            CatalogError.TypeNameRequired => new(400, "VALIDATION", "Nhập tên loại nhiệm vụ"),
            CatalogError.TypeNameTaken => new(409, "MISSION_TYPES_DUPLICATE_NAME", "Đã có loại nhiệm vụ trùng tên"),
            CatalogError.TypeRobotRequired => new(400, "VALIDATION", "Chọn loại robot thực hiện"),
            CatalogError.TypeRobotInUse => new(409, "MISSION_TYPES_ACTIVE_WORK_EXISTS", $"Đang có {Arg(0)} nhiệm vụ chưa xong, chưa đổi được loại robot thực hiện"),
            CatalogError.TypePickupFloor => new(400, "MISSION_TYPES_PICKUP_LOCATION_NOT_FOUND", "Điểm lấy phải nằm trên đúng tầng"),
            CatalogError.TypeTimeoutInvalid => new(400, "VALIDATION", "Thời gian chờ khoa lấy hàng phải từ 30 đến 1800 giây"),
            CatalogError.TypeRobotNoSlots => new(400, "MISSION_TYPES_ROBOT_NO_SLOTS", $"{Arg(0)} không có ngăn chứa hàng"),
            CatalogError.TypeItemOverSlot => new(409, "MISSION_TYPES_ITEM_OVER_SLOT", $"{Arg(0)} cần {Arg(1)} mỗi ngăn, vượt {Arg(2)} kg mỗi ngăn của {Arg(3)}"),
            CatalogError.TypeActiveWork => new(409, "MISSION_TYPES_ACTIVE_WORK_EXISTS", $"Chưa tắt được “{Arg(0)}”: còn {Arg(1)} nhiệm vụ chưa xong"),
            CatalogError.ConfigRange => new(400, "CONFIG_INVALID_REQUEST", $"{Arg(0)} phải là số nguyên từ {Arg(1)} đến {Arg(2)}"),
            CatalogError.ConfigLevelsRange => new(400, "CONFIG_INVALID_REQUEST", "Điểm mức ưu tiên phải là số nguyên từ 0 đến 200"),
            CatalogError.ConfigLevelsOrder => new(400, "CONFIG_INVALID_REQUEST", "Điểm phải tăng dần: Thường < Cao < Khẩn"),
            CatalogError.ConfigWeightsRange => new(400, "CONFIG_INVALID_REQUEST", "Trọng số AI phải là số nguyên từ 1 đến 50"),
            CatalogError.ConfigWeightsOrder => new(400, "CONFIG_INVALID_REQUEST", "Trọng số AI phải không giảm: Thường ≤ Cao ≤ Khẩn"),
            CatalogError.ConfigBetaRange => new(400, "CONFIG_INVALID_REQUEST", "β phải từ 0 đến 1"),
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
    }

    public static FrontendProblem From(UpdateChargingStationResult result, int ports) => result.Error switch
    {
        UpdateChargingStationError.InvalidRequest => new(400, "VALIDATION", "Số cổng sạc phải từ 1 đến 8"),
        UpdateChargingStationError.NotFound => new(404, "NOT_FOUND", "Trạm sạc không còn tồn tại"),
        UpdateChargingStationError.AmbiguousCode => new(409, "LOCATION_AMBIGUOUS_CODE", "Mã vị trí có ở nhiều tầng, hãy báo Administrator"),
        UpdateChargingStationError.CapacityBelowActiveSessions => new(409, "CHARGING_STATIONS_CAPACITY_IN_USE",
            $"Đang có {result.Busy} robot sạc tại đây, không giảm xuống {ports} cổng được"),
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };
}
