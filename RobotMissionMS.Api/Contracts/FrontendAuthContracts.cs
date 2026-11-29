using RobotMissionMS.Business.Features.Auth.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>
/// User shape consumed by the existing React frontend. This is deliberately an
/// API contract rather than a business DTO so UI compatibility does not leak
/// into authentication services.
/// </summary>
public sealed class FrontendUserResponse
{
    public required Guid Id { get; init; }
    public required string Username { get; init; }
    public required string FullName { get; init; }
    public required string Role { get; init; }
    public string? Floor { get; init; }
    public string? FloorName { get; init; }
}

/// <summary>Response returned by login, refresh, and password-change actions.</summary>
public sealed class FrontendAuthSessionResponse
{
    public required string AccessToken { get; init; }
    public required DateTimeOffset AccessTokenExpiresAt { get; init; }
    public required string RefreshToken { get; init; }
    public required DateTimeOffset RefreshTokenExpiresAt { get; init; }
    public required FrontendUserResponse User { get; init; }
    public required bool MustChangePassword { get; init; }

    /// <summary>NEW for a freshly provisioned account, RESET after an admin reset.</summary>
    public string? FirstLoginReason { get; init; }
}

/// <summary>Session bootstrap payload consumed after a browser refresh.</summary>
public sealed class FrontendAuthMeResponse
{
    public required FrontendUserResponse User { get; init; }
    public required bool MustChangePassword { get; init; }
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
        "Ít nhất 8 ký tự.",
        "Có ít nhất một chữ cái và một chữ số.",
        "Không trùng tên đăng nhập.",
        "Không trùng mật khẩu hiện tại."
    ];

    public static FrontendUserResponse ToFrontendUser(this AuthUserResponse user, string? floorName = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new FrontendUserResponse
        {
            Id = user.Id,
            Username = user.Username,
            FullName = user.FullName,
            Role = user.Role,
            Floor = user.Floor,
            FloorName = floorName
        };
    }

    public static FrontendUserResponse ToFrontendUser(this CurrentUserResponse user, string? floorName = null)
        => ToFrontendUser((AuthUserResponse)user, floorName);

    public static FrontendAuthSessionResponse ToFrontendSession(this AuthResponse response, string? floorName = null) => new()
    {
        AccessToken = response.AccessToken,
        AccessTokenExpiresAt = response.AccessTokenExpiresAt,
        RefreshToken = response.RefreshToken,
        RefreshTokenExpiresAt = response.RefreshTokenExpiresAt,
        User = response.User.ToFrontendUser(floorName),
        MustChangePassword = response.MustChangePassword,
        FirstLoginReason = response.FirstLoginReason
    };
}
