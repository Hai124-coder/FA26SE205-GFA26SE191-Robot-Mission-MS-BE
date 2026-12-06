using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.DataAccess.Repositories.Implementations;

public sealed class MissionTypeRepository(RobotMissionDbContext db) : IMissionTypeRepository
{
    public async Task<IReadOnlyList<MissionTypeCatalogRow>> GetMissionTypesAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.MissionTypes.AsNoTracking().OrderBy(type => type.SortOrder).ThenBy(type => type.Code)
            .Select(type => new MissionTypeCatalogRow(type.Id, type.Code, type.Name, type.RobotType.TypeCode,
                type.RobotType.Name, type.Mode, type.PickupKind, type.UsesSlotSensor, type.DepartDelaySec,
                type.WaitTimeoutSec, type.BasePriority, type.IsActive, type.RobotType.MaxLoadPerSlotKg)
            { Description = type.Description }).ToListAsync(cancellationToken);
        return await AttachPickupLocationsAsync(rows, cancellationToken);
    }

    private async Task<IReadOnlyList<MissionTypeCatalogRow>> AttachPickupLocationsAsync(IReadOnlyList<MissionTypeCatalogRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return rows;
        var ids = rows.Select(row => row.Id).ToArray();
        var mappings = await db.MissionTypePickupLocations.AsNoTracking()
            .Where(value => ids.Contains(value.MissionTypeId))
            .Select(value => new { value.MissionTypeId, FloorCode = value.Zone.Code,
                LocationCode = value.Location.Code, LocationName = value.Location.Name })
            .ToListAsync(cancellationToken);
        return rows.Select(row => row with
        {
            PickupLocations = mappings.Where(value => value.MissionTypeId == row.Id)
                .OrderBy(value => value.FloorCode).Select(value => new MissionTypePickupLocationRow(value.FloorCode,
                    value.LocationCode, value.LocationName)).ToList()
        }).ToList();
    }
}
