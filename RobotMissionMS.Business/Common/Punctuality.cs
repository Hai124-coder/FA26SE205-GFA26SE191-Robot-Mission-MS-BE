using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Common;

/// <summary>A delivery is late from this many seconds after its appointment. One setting for the planner, the screens and the reports.</summary>
public static class Punctuality
{
    public const string Key = "Scheduler.GraceSeconds";
    public const int DefaultSeconds = 300;

    public static async Task<int> LateAfterSecondsAsync(this RobotMissionDbContext db, CancellationToken ct) =>
        int.TryParse(await db.SystemSettings.AsNoTracking().Where(setting => setting.Key == Key).Select(setting => setting.Value).SingleOrDefaultAsync(ct), out var seconds) ? seconds : DefaultSeconds;
}
