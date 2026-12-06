using RobotMissionMS.Business.Features.Locations.DTOs;

namespace RobotMissionMS.Business.Features.Locations.Services;

public interface ILocationService
{
    Task<LocationListResult> GetLocationsAsync(LocationListQuery query, string? operatorFloor,
        CancellationToken cancellationToken = default, bool withUsage = false);
    Task<LocationWriteResult<LocationResponse>> CreateLocationAsync(Guid createdByUserId, CreateLocationRequest request,
        CancellationToken cancellationToken = default);
    Task<LocationWriteResult<UpdatedLocationResponse>> UpdateLocationAsync(Guid updatedByUserId, string locationCode, UpdateLocationRequest request,
        CancellationToken cancellationToken = default);
    Task<LocationWriteResult<LocationResponse>> UpdateLocationStatusAsync(Guid updatedByUserId, string locationCode,
        UpdateLocationStatusRequest request, CancellationToken cancellationToken = default);
    Task<LocationWriteResult<LocationResponse>> DeleteLocationAsync(Guid deletedByUserId, string locationCode, CancellationToken cancellationToken = default);
}
