using System.ComponentModel.DataAnnotations;
using RobotMissionMS.Business.Features.Configuration.DTOs;
using RobotMissionMS.Business.Features.Items.DTOs;
using RobotMissionMS.Business.Features.MissionTypes.DTOs;

namespace RobotMissionMS.Business.Features.Catalog.DTOs;

/// <summary>Body of POST /items and PUT /items/{code} (itemModal of engine.js). Code and missionType are read only on POST.</summary>
public sealed class SaveItemRequest
{
    [StringLength(60)] public string? Code { get; init; }
    [StringLength(60)] public string? MissionType { get; init; }
    [StringLength(200)] public string? Name { get; init; }
    [StringLength(60)] public string? Unit { get; init; }
    [StringLength(200)] public string? Pack { get; init; }
    public decimal? Kg { get; init; }
    public decimal? CapPerSlot { get; init; }
    [StringLength(200)] public string? LimitedBy { get; init; }
}

public sealed class SetActiveRequest
{
    public bool? Active { get; init; }
}

/// <summary>Body of PUT /mission-types/{type} (mtypeModal of engine.js). Pickups map a floor code to a location code; "" keeps the default by kind.</summary>
public sealed class SaveMissionTypeRequest
{
    [StringLength(200)] public string? Name { get; init; }
    [StringLength(60)] public string? RobotType { get; init; }
    [StringLength(400)] public string? Description { get; init; }
    public Dictionary<string, string?>? Pickups { get; init; }
    public decimal? ConfirmTimeout { get; init; }
}

/// <summary>Body of PUT /config, the same shape as GET /config (saveCfg of engine.js).</summary>
public sealed class SaveConfigRequest
{
    public decimal? StopProd { get; init; }
    public decimal? LowBat { get; init; }
    public decimal? SchedWait { get; init; }
    public decimal? Timeout { get; init; }
    public Dictionary<string, decimal?>? Levels { get; init; }
    public Dictionary<string, decimal?>? W { get; init; }
    public decimal? Beta { get; init; }
    /// <summary>Minutes before and after an appointment, and the seconds a free robot waits for more orders.</summary>
    public decimal? Early { get; init; }
    public decimal? Late { get; init; }
    public decimal? Gather { get; init; }
}

public sealed record ItemSaved(ItemResponse Item, bool Changed);

/// <summary>Schedules is the number of schedules of the type, told when the type is turned off.</summary>
public sealed record MissionTypeSaved(MissionTypeResponse Type, bool Changed, int Schedules = 0);

public sealed record ConfigSaved(ConfigurationResponse Config, bool Changed);
