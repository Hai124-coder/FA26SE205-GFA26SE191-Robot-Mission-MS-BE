using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface ILocationRepository
{
    Task<IReadOnlyList<LocationRow>> GetLocationsAsync(string? floorCode, LocationKind? kind,
        CancellationToken cancellationToken = default);

    /// <summary>Active locations with this code, on every floor.</summary>
    Task<IReadOnlyList<LocationManagementRow>> FindByCodeAsync(string code, CancellationToken cancellationToken = default);
    Task<FloorLookupRow?> FindFloorAsync(string code, CancellationToken cancellationToken = default);
    Task<bool> NameTakenAsync(Guid floorId, string name, Guid? exceptLocationId, CancellationToken cancellationToken = default);
    Task<bool> PublishedMapContainsNodeAsync(Guid floorId, string nodeCode, CancellationToken cancellationToken = default);
    Task<double?> PublishedMapHeightAsync(Guid floorId, CancellationToken cancellationToken = default);

    /// <summary>The STOP or CHARGER node of the published map nearest to (x, y) in metres within radius, not used by another active location.</summary>
    Task<string?> FindFreeNodeAsync(Guid floorId, double x, double y, double radius, Guid? exceptLocationId, CancellationToken cancellationToken = default);

    /// <summary>A location of this code that was deleted on the floor is used again, as a new one.</summary>
    Task<LocationManagementRow> CreateLocationAsync(LocationCreateRow location, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);
    Task<LocationManagementRow> UpdateLocationAsync(Guid locationId, LocationUpdateRow change, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);
    Task<LocationManagementRow> UpdateLocationStatusAsync(Guid locationId, bool isActive, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);
    Task DeleteLocationAsync(Guid locationId, Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken = default);
    Task<LocationUsageRow> GetUsageAsync(Guid locationId, CancellationToken cancellationToken = default);

    /// <summary>locUse() and locBlockers() of engine.js for every active location of the floors.</summary>
    Task<IReadOnlyDictionary<Guid, LocationUseRow>> GetUsesAsync(IReadOnlyCollection<Guid> floorIds, CancellationToken cancellationToken = default);
}

public sealed record LocationRow(Guid Id, string Code, string Name, string? Description, Guid FloorId, string FloorCode, string FloorName,
    LocationKind Kind, string MapNodeCode, bool IsRestrictedArea, string? RestrictedHours, bool IsActive,
    double? RectX, double? RectY, double? RectW, double? RectH, int? Ports, int? Charging);
public sealed record FloorLookupRow(Guid Id, string Code, string Name, bool IsActive);
public sealed record LocationManagementRow(Guid Id, string Code, string Name, string? Description, Guid FloorId, string FloorCode,
    string FloorName, LocationKind Kind, string MapNodeCode, bool IsRestrictedArea, string? RestrictedHours, bool IsActive,
    bool IsRoom, int? Ports, int? Charging);
public sealed record LocationCreateRow(string Code, string Name, string? Description, Guid FloorId, LocationKind Kind, string MapNodeCode,
    bool IsRestrictedArea, string? RestrictedHours, int? Ports);
public sealed record LocationUpdateRow(string Name, string? Description, LocationKind Kind, string MapNodeCode, bool IsRestrictedArea,
    string? RestrictedHours, int? Ports);
public sealed record LocationUsageRow(IReadOnlyList<string> PendingMissionCodes, IReadOnlyList<string> ActiveScheduleNames,
    int ActiveChargingSessions);

/// <summary>Pickup: the BATCH mission types that load here, Busy when one of them has a mission still open on the floor.</summary>
public sealed record LocationUseRow(IReadOnlyList<string> HomeOf, IReadOnlyList<string> ChargingRobots, int OpenMissionsTo,
    IReadOnlyList<string> UpcomingTrips, IReadOnlyList<(string Name, bool Busy)> PickupOf);
