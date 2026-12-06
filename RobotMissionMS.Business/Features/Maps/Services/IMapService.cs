using RobotMissionMS.Business.Features.Maps.DTOs;

namespace RobotMissionMS.Business.Features.Maps.Services;

public interface IMapService
{
    Task<MapResult<MapImportResponse>> ImportDraftAsync(Guid userId, string floorCode, MapImportRequest request,
        CancellationToken cancellationToken = default);
    Task<MapResult<IReadOnlyList<MapVersionResponse>>> GetVersionsAsync(string floorCode, CancellationToken cancellationToken = default);
    Task<MapResult<MapVersionResponse>> PublishAsync(Guid userId, string floorCode, int versionNo, CancellationToken cancellationToken = default);
    Task<MapResult<MapEdgeUpdateResponse>> UpdateEdgeAsync(Guid userId, string floorCode, string edgeCode, UpdateMapEdgeRequest request,
        CancellationToken cancellationToken = default);
    Task<MapResult<FloorMaintenanceResponse>> UpdateMaintenanceAsync(Guid userId, string floorCode, UpdateFloorMaintenanceRequest request,
        CancellationToken cancellationToken = default);
}
