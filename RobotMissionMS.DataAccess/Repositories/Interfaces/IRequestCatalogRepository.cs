using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface IRequestCatalogRepository
{
    /// <summary>Everything needed to check any number of request rows.</summary>
    Task<RequestCatalogData> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Next public codes of a sequence, for example NV-1000, NV-1001.</summary>
    Task<IReadOnlyList<string>> NextCodesAsync(PublicCode code, int count, CancellationToken cancellationToken = default);
}

public enum PublicCode { Mission, Request, Import, ImportDraft }

/// <summary>Only active items, locations and floors.</summary>
public sealed record RequestCatalogData(IReadOnlyList<CatalogItem> Items, IReadOnlyList<CatalogLocation> Locations,
    IReadOnlyList<CatalogPickup> Pickups);

public sealed record CatalogItem(Guid Id, string Code, string Name, string Unit, string? Packaging, int MaxQtyPerSlot, decimal KgPerUnit,
    Guid MissionTypeId, string MissionType, string MissionTypeName, bool MissionTypeIsActive, MissionMode Mode, LocationKind? PickupKind);

public sealed record CatalogLocation(Guid Id, string Code, string Name, LocationKind Kind, Guid ZoneId, string Floor, string FloorName);

public sealed record CatalogPickup(Guid MissionTypeId, Guid ZoneId, Guid LocationId);
