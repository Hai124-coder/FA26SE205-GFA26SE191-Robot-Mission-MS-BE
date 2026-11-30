using Microsoft.AspNetCore.Mvc;
using RobotMissionMS.Business.Features.Auth.Services;
using RobotMissionMS.Business.Features.Users.Services;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Error code (type) and Vietnamese sentence (detail) of a ProblemDetails, same words as the frontend mock.</summary>
public sealed record FrontendProblem(int Status, string Code, string Detail)
{
    private ProblemDetails ToDetails() => new() { Type = Code, Status = Status, Detail = Detail };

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
}
