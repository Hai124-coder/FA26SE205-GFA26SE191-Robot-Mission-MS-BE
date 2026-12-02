namespace RobotMissionMS.Business.Common;

public static class ClientText
{
    /// <summary>Trims text typed by a user. PostgreSQL text cannot hold the NUL character.</summary>
    public static string Clean(string? value) => (value ?? string.Empty).Replace("\0", string.Empty).Trim();

    public static string Limit(string value, int length) => value.Length <= length ? value : value[..length];
}
