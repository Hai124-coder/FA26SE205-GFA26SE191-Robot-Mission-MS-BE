using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.DataAccess.Repositories.Implementations;

public sealed class RequestCatalogRepository(RobotMissionDbContext db) : IRequestCatalogRepository
{
    public async Task<RequestCatalogData> GetAsync(CancellationToken cancellationToken = default)
    {
        // An item without weight or capacity cannot be split into compartments, so robots cannot carry it.
        var items = await db.Items.AsNoTracking().Where(item => item.IsActive && item.KgPerUnit > 0 && item.MaxQtyPerSlot > 0)
            .OrderBy(item => item.SortOrder).ThenBy(item => item.Code)
            .Select(item => new CatalogItem(item.Id, item.Code, item.Name, item.Unit, item.Packaging, item.MaxQtyPerSlot, item.KgPerUnit!.Value,
                item.MissionTypeId, item.MissionType.Code, item.MissionType.Name, item.MissionType.IsActive, item.MissionType.Mode,
                item.MissionType.PickupKind)).ToListAsync(cancellationToken);
        var locations = await db.Locations.AsNoTracking().Where(location => location.IsActive && location.Zone.IsActive)
            .OrderBy(location => location.SortOrder).ThenBy(location => location.Code)
            .Select(location => new CatalogLocation(location.Id, location.Code, location.Name, location.Kind, location.ZoneId,
                location.Zone.Code, location.Zone.Name)).ToListAsync(cancellationToken);
        var pickups = await db.MissionTypePickupLocations.AsNoTracking()
            .Select(pickup => new CatalogPickup(pickup.MissionTypeId, pickup.ZoneId, pickup.LocationId)).ToListAsync(cancellationToken);
        return new RequestCatalogData(items, locations, pickups);
    }

    public async Task<IReadOnlyList<string>> NextCodesAsync(PublicCode code, int count, CancellationToken cancellationToken = default)
    {
        var (sequence, prefix) = code switch
        {
            PublicCode.Mission => ("public.\"MissionCode_seq\"", "NV-"),
            PublicCode.Request => ("public.\"RequestCode_seq\"", "YC-"),
            PublicCode.Import => ("public.\"ImportCode_seq\"", "NH-"),
            PublicCode.ImportDraft => ("public.\"ImportDraftCode_seq\"", "DR-"),
            _ => throw new ArgumentOutOfRangeException(nameof(code))
        };
        var numbers = await db.Database.SqlQuery<long>($"SELECT nextval({sequence}::regclass) AS \"Value\" FROM generate_series(1, {count})")
            .ToListAsync(cancellationToken);
        return numbers.Order().Select(number => prefix + number).ToList();
    }
}
