namespace RobotMissionMS.Business.Features.Auth.Services;

/// <summary>Same rules and order as pwCheck in the frontend engine.</summary>
public static class PasswordPolicy
{
    public const int MinLength = 8;

    public static ChangePasswordError? Check(string current, string? next, string username)
    {
        if (string.IsNullOrEmpty(next)) return ChangePasswordError.NewPasswordRequired;
        if (next.Length < MinLength) return ChangePasswordError.TooShort;
        if (!next.Any(char.IsLetter) || !next.Any(char.IsAsciiDigit)) return ChangePasswordError.NeedsLetterAndDigit;
        if (string.Equals(next, current, StringComparison.Ordinal)) return ChangePasswordError.PasswordSameAsOld;
        if (string.Equals(next, username, StringComparison.OrdinalIgnoreCase)) return ChangePasswordError.SameAsUsername;
        return null;
    }
}
