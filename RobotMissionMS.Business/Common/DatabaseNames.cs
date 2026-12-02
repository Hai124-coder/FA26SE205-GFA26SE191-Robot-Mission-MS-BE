using System.Text.Json;

namespace RobotMissionMS.Business.Common;

/// <summary>Enum names as stored in PostgreSQL and sent to the frontend: IN_PROGRESS, DELIVERY_FAILED.</summary>
public static class DatabaseNames
{
    public static string Of<T>(T value) where T : struct, Enum => JsonNamingPolicy.SnakeCaseUpper.ConvertName(value.ToString());

    public static bool TryParse<T>(string? text, out T value) where T : struct, Enum
    {
        foreach (var candidate in Enum.GetValues<T>())
        {
            if (!string.Equals(Of(candidate), text?.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            value = candidate;
            return true;
        }
        value = default;
        return false;
    }
}
