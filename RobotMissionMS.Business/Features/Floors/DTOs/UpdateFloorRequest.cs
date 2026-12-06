namespace RobotMissionMS.Business.Features.Floors.DTOs;

public sealed class UpdateFloorRequest
{
    public string? Name { get; init; }
    public string? Description { get; init; }

    /// <summary>Background of the published map: a data URL of an image, an empty string to remove it, null to keep it.</summary>
    public string? Background { get; init; }
}
