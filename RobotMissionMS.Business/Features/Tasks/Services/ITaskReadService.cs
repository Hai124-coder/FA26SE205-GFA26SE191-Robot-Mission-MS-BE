using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Tasks.DTOs;

namespace RobotMissionMS.Business.Features.Tasks.Services;

public interface ITaskReadService
{
    Task<TaskListResult> GetTasksAsync(TaskListQuery query, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskQueueResult> GetQueueAsync(TaskQueueQuery query, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskDetailResult> GetTaskAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskRequestResult> GetByRequestAsync(string requestCode, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskTimelineResult> GetTimelineAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default);
}

public sealed class TaskListResult
{
    private TaskListResult(PagedResponse<TaskListItemResponse>? response, TaskReadError? error) { Response = response; Error = error; }
    public PagedResponse<TaskListItemResponse>? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskListResult Success(PagedResponse<TaskListItemResponse> response) => new(response, null);
    public static TaskListResult Failure(TaskReadError error) => new(null, error);
}

public sealed class TaskDetailResult
{
    private TaskDetailResult(TaskResponse? response, TaskReadError? error) { Response = response; Error = error; }
    public TaskResponse? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskDetailResult Success(TaskResponse response) => new(response, null);
    public static TaskDetailResult Failure(TaskReadError error) => new(null, error);
}

public sealed class TaskRequestResult
{
    private TaskRequestResult(IReadOnlyList<TaskResponse>? response, TaskReadError? error) { Response = response; Error = error; }
    public IReadOnlyList<TaskResponse>? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskRequestResult Success(IReadOnlyList<TaskResponse> response) => new(response, null);
    public static TaskRequestResult Failure(TaskReadError error) => new(null, error);
}

public sealed class TaskQueueResult
{
    private TaskQueueResult(TaskQueueResponse? response, TaskReadError? error) { Response = response; Error = error; }
    public TaskQueueResponse? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskQueueResult Success(TaskQueueResponse response) => new(response, null);
    public static TaskQueueResult Failure(TaskReadError error) => new(null, error);
}

public sealed class TaskTimelineResult
{
    private TaskTimelineResult(TaskTimelineResponse? response, TaskReadError? error) { Response = response; Error = error; }
    public TaskTimelineResponse? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskTimelineResult Success(TaskTimelineResponse response) => new(response, null);
    public static TaskTimelineResult Failure(TaskReadError error) => new(null, error);
}

public enum TaskReadError { InvalidQuery, NotFound, FloorForbidden }
