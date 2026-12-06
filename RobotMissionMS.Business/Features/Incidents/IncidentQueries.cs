using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Incidents;

internal static class IncidentQueries
{
    private const string MinBatteryKey = "Battery.MinDispatchPercent";
    private const string HeartbeatKey = "Robot.HeartbeatTimeoutSeconds";

    /// <summary>spare() of engine.js: same type, same floor, free, connected, enough battery; the fullest battery first.</summary>
    public static async Task<Robot?> SpareRobotAsync(this RobotMissionDbContext db, Robot robot, CancellationToken ct)
    {
        var minimum = await db.MinDispatchBatteryAsync(ct);
        var candidates = await db.Robots.Where(value => value.Id != robot.Id && value.RobotTypeId == robot.RobotTypeId && value.ZoneId == robot.ZoneId
                && value.State == RobotState.Available && value.IsConnected && !value.AwaitingFirstConnection && value.SuspendRequestedAt == null
                && value.DecommissionedAt == null && value.Battery >= minimum)
            .OrderByDescending(value => value.Battery).ThenBy(value => value.RobotCode).ToListAsync(ct);
        foreach (var candidate in candidates)
            if (!await db.HasRobotWorkAsync(candidate.Id, ct)) return candidate;
        return null;
    }

    public static Task<int> MinDispatchBatteryAsync(this RobotMissionDbContext db, CancellationToken ct) => db.SettingAsync(MinBatteryKey, 20, ct);
    public static Task<int> HeartbeatTimeoutAsync(this RobotMissionDbContext db, CancellationToken ct) => db.SettingAsync(HeartbeatKey, 5, ct);

    private static async Task<int> SettingAsync(this RobotMissionDbContext db, string key, int fallback, CancellationToken ct)
    {
        var text = await db.SystemSettings.AsNoTracking().Where(setting => setting.Key == key).Select(setting => setting.Value).SingleOrDefaultAsync(ct);
        return int.TryParse(text, out var value) ? value : fallback;
    }
}
