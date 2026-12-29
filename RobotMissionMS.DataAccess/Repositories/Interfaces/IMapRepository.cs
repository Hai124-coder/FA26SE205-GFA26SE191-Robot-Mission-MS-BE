using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface IMapRepository
{
    Task<MapFloorRow?> FindFloorAsync(string floorCode, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MapVersionRow>> GetVersionsAsync(Guid floorId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> FindActiveLocationCodesWithoutNodesAsync(Guid floorId, IReadOnlyCollection<string> nodeCodes,
        CancellationToken cancellationToken = default);
    Task<PublishedMapShapeRow?> GetPublishedShapeAsync(Guid floorId, CancellationToken cancellationToken = default);
    Task<MapVersionRow> CreateDraftAsync(Guid floorId, string sourceJson, string? backgroundImagePath, double widthM, double heightM, double? corridorY,
        IReadOnlyList<MapNodeCreateRow> nodes, IReadOnlyList<MapEdgeCreateRow> edges, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);
    Task<MapPublishData> PublishAsync(Guid floorId, int versionNo, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);
    Task<MapEdgeUpdateData> UpdateEdgeAsync(Guid floorId, string fromCode, string toCode, bool isBlocked, string? reason, Guid userId,
        DateTime occurredAtUtc, CancellationToken cancellationToken = default);
    Task<FloorMaintenanceData?> UpdateMaintenanceAsync(Guid floorId, bool enabled, Guid userId, DateTime occurredAtUtc,
        CancellationToken cancellationToken = default);
}

public sealed record MapFloorRow(Guid Id, string Code, string Name);
public sealed record MapVersionRow(int VersionNo, MapVersionStatus Status, double WidthM, double HeightM,
    DateTime ImportedAt, string? ImportedBy, DateTime? PublishedAt, int NodeCount, int EdgeCount);
public sealed record MapNodeCreateRow(string Code, NodeType NodeType, double X, double Y);
public sealed record MapEdgeCreateRow(string FromCode, string ToCode, double DistanceMeters, bool IsBidirectional);

/// <summary>What the Webots world was built from: floor size and node coordinates of the published map.</summary>
public sealed record PublishedMapShapeRow(double WidthM, double HeightM, double? CorridorY, string? BackgroundImagePath,
    IReadOnlyDictionary<string, (double X, double Y)> Nodes);
public enum MapPublishDataKind { Success, VersionNotFound, VersionNotDraft, LocationsUseRemovedNodes, WorldMismatch, MaintenanceRequired, TripsRunning }
public sealed record MapPublishData(MapPublishDataKind Kind, MapVersionRow? Version, IReadOnlyList<string> Details);
public enum MapEdgeUpdateData { Success, EdgeNotFound }
public sealed record FloorMaintenanceData(string FloorCode, ZoneMode OperationMode, int ActiveTripCount);
