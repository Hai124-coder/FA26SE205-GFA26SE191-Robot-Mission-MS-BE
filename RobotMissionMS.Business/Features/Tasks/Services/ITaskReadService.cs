using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Tasks.DTOs;

namespace RobotMissionMS.Business.Features.Tasks.Services;

public interface ITaskReadService
{
    Task<TaskListResult> GetTasksAsync(TaskListQuery query, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskQueueResult> GetQueueAsync(TaskQueueQuery query, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskDetailResult> GetTaskAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskRequestResult> GetByRequestAsync(string requestCode, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskHistoryResult> GetHistoryAsync(TaskHistoryQuery query, string? operatorFloor, CancellationToken cancellationToken = default);
    Task<TaskTimelineResult> GetTimelineAsync(string code, string? operatorFloor, CancellationToken cancellationToken = default);
}

public sealed class TaskListResult
{
    private TaskListResult(PagedResponse<TaskResponse>? response, TaskReadError? error) { Response = response; Error = error; }
    public PagedResponse<TaskResponse>? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskListResult Success(PagedResponse<TaskResponse> response) => new(response, null);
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
    private TaskTimelineResult(IReadOnlyList<TaskTimelineEvent>? response, TaskReadError? error) { Response = response; Error = error; }
    public IReadOnlyList<TaskTimelineEvent>? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskTimelineResult Success(IReadOnlyList<TaskTimelineEvent> response) => new(response, null);
    public static TaskTimelineResult Failure(TaskReadError error) => new(null, error);
}

public sealed class TaskHistoryResult
{
    private TaskHistoryResult(IReadOnlyList<TaskHistoryItem>? response, TaskReadError? error) { Response = response; Error = error; }
    public IReadOnlyList<TaskHistoryItem>? Response { get; }
    public TaskReadError? Error { get; }
    public bool IsSuccess => Response is not null;
    public static TaskHistoryResult Success(IReadOnlyList<TaskHistoryItem> response) => new(response, null);
    public static TaskHistoryResult Failure(TaskReadError error) => new(null, error);
}

public enum TaskReadError { InvalidQuery, NotFound, FloorForbidden }
