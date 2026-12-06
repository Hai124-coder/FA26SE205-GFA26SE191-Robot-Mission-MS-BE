using RobotMissionMS.Business.Features.Schedules.DTOs;

namespace RobotMissionMS.Business.Features.Schedules.Services;

/// <summary>SC-15 by schedule code (LD-01). operatorFloor is the floor of the Operator who writes; another floor gives FloorForbidden.</summary>
public interface IScheduleService
{
    Task<IReadOnlyList<ScheduleResponse>> ListAsync(string? floor, CancellationToken ct = default);
    Task<ScheduleWriteResult> CreateAsync(Guid user, string operatorFloor, ScheduleRequest request, CancellationToken ct = default);
    Task<ScheduleWriteResult> UpdateAsync(string code, Guid user, string operatorFloor, ScheduleRequest request, CancellationToken ct = default);
    Task<ScheduleWriteResult> SetStatusAsync(string code, Guid user, string operatorFloor, bool active, CancellationToken ct = default);
    Task<ScheduleWriteResult> DeleteAsync(string code, Guid user, string operatorFloor, CancellationToken ct = default);
    Task<ScheduleWriteResult> RunAsync(string code, Guid user, string operatorFloor, string? key, CancellationToken ct = default);
}
