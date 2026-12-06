using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.Locations.DTOs;

public sealed class CreateLocationRequest
{
    public string? Code { get; init; }
    public string? Name { get; init; }
    public string? Floor { get; init; }
    public string? Kind { get; init; }

    /// <summary>Node of the published map. Left out: the free STOP or CHARGER node nearest to X, Y.</summary>
    [StringLength(50)] public string? MapNodeCode { get; init; }

    /// <summary>Metres from the left and the top edge of the floor plan, where the Administrator clicked.</summary>
    public double? X { get; init; }
    public double? Y { get; init; }

    /// <summary>Charging ports, for CHARGER and CLEAN_STATION.</summary>
    public int? Ports { get; init; }
    public string? Description { get; init; }
    public bool IsRestrictedArea { get; init; }
    [StringLength(50)] public string? RestrictedHours { get; init; }
}
