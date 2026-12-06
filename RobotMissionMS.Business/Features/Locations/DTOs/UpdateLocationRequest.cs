using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.Locations.DTOs;

/// <summary>Fields left out keep their value. The floor of a location does not change.</summary>
public sealed class UpdateLocationRequest
{
    public string? Name { get; init; }
    public string? Floor { get; init; }
    public string? Kind { get; init; }
    [StringLength(50)] public string? MapNodeCode { get; init; }

    /// <summary>Metres from the left and the top edge of the floor plan; only for points, rooms keep their place.</summary>
    public double? X { get; init; }
    public double? Y { get; init; }
    public int? Ports { get; init; }
    public string? Description { get; init; }
    public bool? IsRestrictedArea { get; init; }
    [StringLength(50)] public string? RestrictedHours { get; init; }
}
