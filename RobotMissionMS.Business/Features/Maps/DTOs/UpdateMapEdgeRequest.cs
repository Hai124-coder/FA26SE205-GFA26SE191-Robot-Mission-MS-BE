using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.Maps.DTOs;

public sealed class UpdateMapEdgeRequest
{
    public bool Blocked { get; init; }
    [StringLength(500)] public string? Reason { get; init; }
}

public sealed record MapEdgeUpdateResponse(string Code, bool Blocked, string? Reason);
