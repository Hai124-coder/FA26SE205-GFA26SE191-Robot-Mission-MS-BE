using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.Items.DTOs;

public sealed class ItemListQuery
{
    [StringLength(50)] public string? MissionType { get; init; }
    /// <summary>Left out: the items that can be ordered. false: only the items the Administrator switched off, so that they can be switched on again.</summary>
    public bool? Active { get; init; }
}
