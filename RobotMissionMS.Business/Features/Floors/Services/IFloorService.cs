using RobotMissionMS.Business.Features.Floors.DTOs;

namespace RobotMissionMS.Business.Features.Floors.Services;

public interface IFloorService
{
    Task<FloorListResult> GetFloorsAsync(FloorListQuery query, CancellationToken cancellationToken = default);
    Task<FloorMapResult> GetPublishedMapAsync(string floorCode, CancellationToken cancellationToken = default);
    Task<FloorWriteResult<CreatedFloorResponse>> CreateFloorAsync(Guid createdByUserId, CreateFloorRequest request,
        CancellationToken cancellationToken = default);
    Task<FloorWriteResult<UpdatedFloorResponse>> UpdateFloorAsync(Guid updatedByUserId, string floorCode, UpdateFloorRequest request,
        CancellationToken cancellationToken = default);
    Task<FloorWriteResult<FloorResponse>> DeleteFloorAsync(Guid deletedByUserId, string floorCode, CancellationToken cancellationToken = default);
}
