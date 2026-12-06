using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface IFloorRepository
{
    Task<IReadOnlyList<FloorRow>> GetFloorsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, FloorUsageRow>> GetUsageAsync(CancellationToken cancellationToken = default);
    Task<FloorRow?> FindFloorByCodeAsync(string floorCode, CancellationToken cancellationToken = default);
    Task<bool> NameTakenAsync(string name, Guid? exceptZoneId, CancellationToken cancellationToken = default);
    Task<PublishedMapRow?> GetPublishedMapAsync(Guid zoneId, CancellationToken cancellationToken = default);
    Task<bool> HasPublishedMapAsync(Guid zoneId, CancellationToken cancellationToken = default);

    /// <summary>A new floor; with copyFrom its published map and active locations are copied under the new code.</summary>
    Task<(FloorRow Floor, int CopiedLocations)> CreateFloorAsync(string code, string name, string? description, FloorRow? copyFrom, Guid userId,
        DateTime occurredAtUtc, CancellationToken cancellationToken = default);

    /// <summary>background: null keeps it, empty removes it. Changed is false when nothing differs.</summary>
    Task<(FloorRow Floor, bool Changed)> UpdateFloorAsync(Guid zoneId, string name, string? description, string? background,
        Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken = default);

    /// <summary>Soft delete of floorDelDo(): the floor, its locations and its schedules stop being active; history stays.</summary>
    Task<FloorDeleteData> DeleteFloorAsync(Guid zoneId, Guid userId, DateTime occurredAtUtc, CancellationToken cancellationToken = default);
}

public sealed record FloorRow(Guid Id, string Code, string Name, string? Description, bool IsActive, ZoneMode OperationMode);
public sealed record FloorUsageRow(bool HasBackground, int Locations, int Robots, int OpenTasks, int Schedules, int ActiveTrips);
public sealed record FloorDeleteData(bool Deleted, bool OnlyFloor, int Robots, int OpenTasks);
public sealed record PublishedMapRow(Guid Id, int VersionNo, string? BackgroundImagePath, double WidthM, double HeightM, double? CorridorY,
    IReadOnlyList<MapNodeRow> Nodes, IReadOnlyList<MapEdgeRow> Edges);
public sealed record MapNodeRow(Guid Id, string Code, NodeType NodeType, double X, double Y);
public sealed record MapEdgeRow(Guid Id, string FromCode, string ToCode, double DistanceMeters, bool IsBidirectional, bool IsBlocked, string? BlockReason);
