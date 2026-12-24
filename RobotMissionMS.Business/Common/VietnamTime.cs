using System.Text.RegularExpressions;

namespace RobotMissionMS.Business.Common;

/// <summary>Operating time of the hospital. The database keeps UTC; the frontend shows HH:MM.</summary>
public static partial class VietnamTime
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(7);

    public static DateTimeOffset Local(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToOffset(Offset);
    public static string Clock(DateTime utc) => Local(utc).ToString("HH':'mm");

    /// <summary>UTC instant of the start of the local day that contains the given instant.</summary>
    public static DateTime StartOfDay(DateTime utc) => DateTime.SpecifyKind(Local(utc).Date - Offset, DateTimeKind.Utc);

    public static DateTime StartOfDay(DateOnly day) => DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue) - Offset, DateTimeKind.Utc);

    public static DateTime Today(TimeSpan time, DateTime nowUtc) => StartOfDay(nowUtc) + time;

    /// <summary>
    /// The from and to of a list. A value without a time zone ("2026-12-24") is a time of the hospital, and a last day counts as a whole.
    /// Compare with &gt;= RangeStart and &lt; RangeEnd.
    /// </summary>
    public static DateTime RangeStart(DateTime from) =>
        from.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(from - Offset, DateTimeKind.Utc) : from.ToUniversalTime();

    public static DateTime RangeEnd(DateTime to) => RangeStart(to.TimeOfDay == TimeSpan.Zero ? to.AddDays(1) : to);

    /// <summary>
    /// A deadline written as a clock time only ("00:30"). It means today, unless that moment is more than 12 hours ago:
    /// a file sent at 23:50 with deadline 00:30 means 00:30 tomorrow, while 17:00 read at 23:50 is really late.
    /// </summary>
    public static DateTime NextDeadline(TimeSpan time, DateTime nowUtc)
    {
        var today = Today(time, nowUtc);
        return nowUtc - today > TimeSpan.FromHours(12) ? today.AddDays(1) : today;
    }

    /// <summary>"7:05" or "07:05".</summary>
    public static bool TryParseClock(string? text, out TimeSpan time)
    {
        time = default;
        var match = ClockPattern().Match(text ?? string.Empty);
        if (!match.Success) return false;
        var hours = int.Parse(match.Groups[1].Value);
        var minutes = int.Parse(match.Groups[2].Value);
        if (hours > 23 || minutes > 59) return false;
        time = new TimeSpan(hours, minutes, 0);
        return true;
    }

    [GeneratedRegex(@"\A([0-9]{1,2}):([0-9]{2})\z")]
    private static partial Regex ClockPattern();
}
