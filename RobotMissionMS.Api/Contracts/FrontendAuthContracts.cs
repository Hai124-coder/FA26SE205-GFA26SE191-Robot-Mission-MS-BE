using RobotMissionMS.Business.Features.Auth.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Response returned by login, refresh, and password-change actions.</summary>
public sealed class FrontendAuthSessionResponse
{
    public required string AccessToken { get; init; }
    public required DateTimeOffset AccessTokenExpiresAt { get; init; }
    public required string RefreshToken { get; init; }
    public required DateTimeOffset RefreshTokenExpiresAt { get; init; }
    public required FrontendUser User { get; init; }
    public required bool MustChangePassword { get; init; }

    /// <summary>NEW for a freshly provisioned account, RESET after an admin reset.</summary>
    public string? FirstLoginReason { get; init; }
}

/// <summary>Session bootstrap payload consumed after a browser refresh.</summary>
public sealed class FrontendAuthMeResponse
{
    public required FrontendUser User { get; init; }
    public required bool MustChangePassword { get; init; }
    public required string Role { get; init; }
    public required IReadOnlyList<string> PasswordRules { get; init; }
    public IReadOnlyList<string> Screens { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ReadOnlyScreens { get; init; } = Array.Empty<string>();
    public int PendingResetRequests { get; init; }
}

/// <summary>Response of GET /auth/password-rules.</summary>
public sealed class PasswordRulesResponse
{
    public required IReadOnlyList<string> Rules { get; init; }
}

public static class FrontendAuthContractMapper
{
    public static readonly IReadOnlyList<string> PasswordRules =
    [
        "Ít nhất 8 ký tự",
        "Có cả chữ và số",
        "Khác mật khẩu đang dùng và khác tên đăng nhập"
    ];

    public static FrontendAuthSessionResponse ToFrontendSession(this AuthResponse response, FrontendUser user) => new()
    {
        AccessToken = response.AccessToken,
        AccessTokenExpiresAt = response.AccessTokenExpiresAt,
        RefreshToken = response.RefreshToken,
        RefreshTokenExpiresAt = response.RefreshTokenExpiresAt,
        User = user,
        MustChangePassword = response.MustChangePassword,
        FirstLoginReason = response.FirstLoginReason
    };
}
