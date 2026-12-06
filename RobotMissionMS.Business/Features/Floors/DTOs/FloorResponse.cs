namespace RobotMissionMS.Business.Features.Floors.DTOs;

/// <summary>One hospital floor. In the database, a floor is stored as a Zone.</summary>
public sealed class FloorResponse
{
    public required Guid Id { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required bool IsActive { get; init; }

    /// <summary>NORMAL, DRAINING (maintenance asked, trips still running) or MAINTENANCE.</summary>
    public required string OperationMode { get; init; }
    public bool HasBackground { get; init; }
    public FloorUsageResponse? Usage { get; init; }
}

/// <summary>floorUse() of engine.js.</summary>
public sealed record FloorUsageResponse(int Locations, int Robots, int OpenTasks, int Schedules);

public sealed record CreatedFloorResponse(FloorResponse Floor, int CopiedLocations);
public sealed record UpdatedFloorResponse(FloorResponse Floor, bool Changed);
