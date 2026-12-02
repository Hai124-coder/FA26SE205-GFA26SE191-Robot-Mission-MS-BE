namespace RobotMissionMS.Business.Features.Tasks.DTOs;

public sealed class UpdateTaskRequest
{
    public string? Quantity { get; init; }
    public string? Priority { get; init; }
    public string? Deadline { get; init; }
    public string? Note { get; init; }
}

public sealed class CancelTaskRequest
{
    public string? Reason { get; init; }
}
