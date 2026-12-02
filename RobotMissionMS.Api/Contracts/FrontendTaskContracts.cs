using System.Text.Json;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Tasks.DTOs;
using RobotMissionMS.Business.Features.Tasks.Services;

namespace RobotMissionMS.Api.Contracts;

public sealed record FrontendTaskForm(JsonElement Quantity, string? Priority, string? Deadline, string? Note)
{
    public UpdateTaskRequest ToRequest() => new() { Quantity = FrontendJson.Text(Quantity), Priority = Priority, Deadline = Deadline, Note = Note };
}

public sealed record FrontendTaskQueue(string Filter, IReadOnlyList<FrontendQueueFilter> Filters,
    IReadOnlyList<FrontendTask> Items, FrontendQueueStats Stats, int PendingCount);
public sealed record FrontendQueueFilter(string Key, string Label, int Count);
public sealed record FrontendQueueStats(int Waiting, long OldestWaitSeconds, int Running, int Overdue, int FailedOpen);
public sealed record FrontendTaskResponse(FrontendTask Task);
public sealed record FrontendTaskMutation(FrontendTask Task, bool Changed);
public sealed record FrontendTask(string Id, string? RequestCode, int Part, int Parts, string Type, string TypeName,
    string? ItemCode, string ItemText, int? Quantity, string? Unit, int? CapPerSlot, decimal WeightKg, string Note,
    string UserNote, string? Department, string? DepartmentName, string Floor, string Priority, string? Deadline,
    bool Late, long WaitedSeconds, FrontendScore? Score, string Status, string StatusLabel, string StatusTone,
    string? RobotId, int? Slot, string FailReason, int FailCount, bool Onboard, IReadOnlyList<string> Actions);
public sealed record FrontendScore(int Level, int Deadline, int Wait, int Requeue, int Total);

public static class FrontendTaskContractMapper
{
    public static FrontendTaskQueue ToFrontend(this TaskQueueResponse queue, string? filter)
    {
        var all = queue.Items.Select(task => task.ToFrontend()).ToList();
        var groups = new List<(string Key, string Label, List<FrontendTask> Items)>
        {
            ("all", "Tất cả", all), ("wait", "Chờ điều phối", all.Where(IsWaiting).ToList()),
            ("run", "Đang thực hiện", all.Where(IsRunning).ToList()), ("fail", "Giao không thành công", all.Where(IsFailed).ToList())
        };
        groups.AddRange(queue.Types.Select(type => (type.Code, type.Name, all.Where(task => task.Type == type.Code).ToList())));
        var selected = groups.FirstOrDefault(group => group.Key == filter, groups[0]);
        var waiting = groups[1].Items;
        return new FrontendTaskQueue(selected.Key, groups.Select(group => new FrontendQueueFilter(group.Key, group.Label, group.Items.Count)).ToList(),
            selected.Items, new FrontendQueueStats(waiting.Count, waiting.Select(task => task.WaitedSeconds).DefaultIfEmpty().Max(), groups[2].Items.Count,
                all.Count(task => task.Late), groups[3].Items.Count), waiting.Count);
    }

    public static FrontendTask ToFrontend(this TaskResponse task)
    {
        var (label, tone) = Status(task.Status);
        var item = task.ItemCode is null ? null : $"{task.ItemName} × {task.Quantity} {task.Unit}".Trim();
        var note = task.Note ?? string.Empty;
        return new FrontendTask(task.MissionCode, task.RequestCode, task.PartNo, task.PartCount, task.MissionType, task.MissionTypeName, task.ItemCode,
            item ?? (note.Length > 0 ? note : task.MissionTypeName), task.Quantity, task.Unit, task.MaxQtyPerSlot, task.WeightKg ?? 0,
            item is null ? note : note.Length > 0 ? $"{item} · {note}" : item, item is null ? string.Empty : note, task.Department, task.DepartmentName, task.Floor,
            task.Priority, task.DeadlineAt is { } deadline ? VietnamTime.Clock(deadline) : null, task.IsLate, task.WaitedSeconds, ToFrontend(task.Score),
            task.Status, label, tone, task.RobotCode, task.SlotNo, task.FailNote ?? string.Empty, task.FailCount, task.IsOnboard, task.Actions);
    }

    private static FrontendScore? ToFrontend(QueueScore? score) =>
        score is null ? null : new FrontendScore(score.Level, score.Deadline, score.Wait, score.Requeue, score.Total);

    private static bool IsWaiting(FrontendTask task) => task.Status is "PENDING" or "RESCHEDULED";
    private static bool IsRunning(FrontendTask task) => task.Status is "ASSIGNED" or "IN_PROGRESS";
    private static bool IsFailed(FrontendTask task) => task.Status == "DELIVERY_FAILED";

    // mst() of engine.js.
    internal static (string Label, string Tone) Status(string status) => status switch
    {
        "PENDING" => ("Chờ điều phối", "muted"), "RESCHEDULED" => ("Chờ giao lại", "warn"), "ASSIGNED" => ("Đã giao robot", "accent"),
        "IN_PROGRESS" => ("Đang giao", "accent"), "COMPLETED" => ("Hoàn thành", "ok"), "COMPLETED_BY_HUMAN" => ("Người giao tay", "ok"),
        "DELIVERY_FAILED" => ("Giao không thành công", "warn"), "CANCELLED" => ("Đã huỷ", "muted"), _ => (status, "muted")
    };
}
