using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;

namespace RobotMissionMS.Tests;

/// <summary>Stands for the AI scheduler: answers with what a test gives, and keeps the requests it got.</summary>
public sealed class FakeAiScheduler : IAiScheduler
{
    private readonly List<AiPlanRequest> requests = [];

    public bool Enabled { get; set; }
    /// <summary>Null answer: the AI is down.</summary>
    public Func<AiPlanRequest, AiPlanReply?> Answer { get; set; } = _ => null;

    public IReadOnlyList<AiPlanRequest> Requests
    {
        get { lock (requests) return requests.ToList(); }
    }

    public Task<AiPlanReply?> PlanAsync(AiPlanRequest request, CancellationToken cancellationToken = default)
    {
        lock (requests) requests.Add(request);
        return Task.FromResult(Answer(request));
    }

    public void Reset()
    {
        Enabled = false;
        Answer = _ => null;
        lock (requests) requests.Clear();
    }

    /// <summary>One trip: a pickup of all the missions, then one delivery per mission in the given order.</summary>
    public static AiPlanTrip Trip(string robot, string pickup, IReadOnlyList<AiPlanTask> tasks) =>
        new(robot, [new AiPlanStop(1, pickup, "PICKUP", tasks.Select(task => task.TaskId).ToList()),
            .. tasks.Select((task, index) => new AiPlanStop(index + 2, task.Dropoff, "DELIVER", [task.TaskId]))]);
}
