using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Tasks.Services;

public static class MissionQueries
{
    public static Task<int> CountWaitingAsync(this RobotMissionDbContext db, Guid zoneId, CancellationToken cancellationToken) =>
        db.Missions.AsNoTracking().CountAsync(mission => mission.ZoneId == zoneId
            && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled), cancellationToken);
}
