using Microsoft.EntityFrameworkCore;

namespace RobotMissionMS.DataAccess.Persistence;

public static class TripCodes
{
    /// <summary>CH-100, CH-101… (migration 025). Taken before the insert because the order sent to the robot carries it.</summary>
    public static async Task<string> NextTripCodeAsync(this RobotMissionDbContext db, CancellationToken ct) =>
        "CH-" + await db.Database.SqlQuery<long>($"SELECT nextval('public.\"TripCode_seq\"'::regclass) AS \"Value\"").SingleAsync(ct);
}
