namespace RobotMissionMS.Business.Features.Floors.DTOs;

public sealed class CreateFloorRequest
{
    public string? Code { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }

    /// <summary>Floor whose published map and locations are copied (saveFloor() of engine.js); null for an empty map.</summary>
    public string? CopyFrom { get; init; }
}
