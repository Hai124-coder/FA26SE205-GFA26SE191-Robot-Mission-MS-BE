using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.DataAccess.Repositories.Implementations;

public sealed class ConfigurationRepository(RobotMissionDbContext db) : IConfigurationRepository
{
    public async Task<IReadOnlyDictionary<string, string>> GetValuesAsync(IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken = default)
    {
        var rows = await db.SystemSettings.AsNoTracking().Where(setting => keys.Contains(setting.Key))
            .Select(setting => new { setting.Key, setting.Value }).ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
    }
}
