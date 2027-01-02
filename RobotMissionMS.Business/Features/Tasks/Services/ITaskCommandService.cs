using RobotMissionMS.Business.Features.Tasks.DTOs;

namespace RobotMissionMS.Business.Features.Tasks.Services;

public interface ITaskCommandService
{
    Task<TaskCommandResult> UpdateAsync(string code, Guid userId, string floor, UpdateTaskRequest request, CancellationToken cancellationToken = default);
    Task<TaskCommandResult> CancelAsync(string code, Guid userId, string floor, CancelTaskRequest request, CancellationToken cancellationToken = default);
    Task<TaskCommandResult> RedeliverAsync(string code, Guid userId, string floor, CancellationToken cancellationToken = default);
}

/// <summary>MaxQuantity and Unit describe one compartment and come with QuantityInvalid.</summary>
public sealed record TaskCommandResult(bool Changed, TaskCommandError? Error = null, int MaxQuantity = 0, string? Unit = null)
{
    public bool IsSuccess => Error is null;
    public static TaskCommandResult Failure(TaskCommandError error) => new(false, error);
}

public enum TaskCommandError
{
    NotFound, FloorForbidden, NotPending, NotCancellable, NotFailed, CargoOnRobot,
    QuantityInvalid, PriorityInvalid, DeadlineInvalid, DeadlinePassed, NoteTooLong, UrgentReasonMissing
}
