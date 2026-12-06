namespace RobotMissionMS.Business.Features.Locations.DTOs;

public sealed class LocationResponse
{
    public required Guid Id { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required string Floor { get; init; }
    public required string FloorName { get; init; }
    public required string Kind { get; init; }
    public required string MapNodeCode { get; init; }
    public required bool IsRestrictedArea { get; init; }
    public string? RestrictedHours { get; init; }
    public required bool IsActive { get; init; }

    /// <summary>Room rectangle in metres, y grows to the north; null for points.</summary>
    public double? RectX { get; init; }
    public double? RectY { get; init; }
    public double? RectW { get; init; }
    public double? RectH { get; init; }
    /// <summary>Charging ports, null when the location is not a charging station.</summary>
    public int? Ports { get; init; }
    /// <summary>Robots charging there now, null when the location is not a charging station.</summary>
    public int? Charging { get; init; }
    /// <summary>locUse() of engine.js, only filled for the Administrator.</summary>
    public IReadOnlyList<string>? UsedBy { get; init; }
    /// <summary>locBlockers() of engine.js: reasons that stop a delete, only filled for the Administrator.</summary>
    public IReadOnlyList<string>? Blockers { get; init; }
}

public sealed record UpdatedLocationResponse(LocationResponse Location, bool Changed);
