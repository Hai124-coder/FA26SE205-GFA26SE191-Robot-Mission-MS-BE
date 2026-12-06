using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface IMissionTypeRepository
{
    Task<IReadOnlyList<MissionTypeCatalogRow>> GetMissionTypesAsync(CancellationToken cancellationToken = default);
}

public sealed record MissionTypeCatalogRow(Guid Id, string Code, string Name, string RobotTypeCode, string RobotTypeName,
    MissionMode Mode, LocationKind? PickupKind, bool UsesSlotSensor, int DepartDelaySec, int WaitTimeoutSec, int BasePriority,
    bool IsActive, decimal? MaxLoadPerSlotKg)
{
    public string? Description { get; init; }
    public IReadOnlyList<MissionTypePickupLocationRow> PickupLocations { get; init; } = [];
}

public sealed record MissionTypePickupLocationRow(string FloorCode, string LocationCode, string LocationName);
