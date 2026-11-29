using System.ComponentModel.DataAnnotations;

namespace RobotMissionMS.Business.Features.Plans.DTOs;

// The established React client sends public robot codes (for example ROB-01),
// whereas the command service uses internal GUIDs.  The API controller resolves
// either a code or a GUID before calling the service.
public sealed class PlanTaskAssignmentRequest { public string? RobotId { get; init; } }
public sealed class PlanTaskPriorityRequest { [Required, StringLength(20)] public string? Priority { get; init; } }
