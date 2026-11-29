using RobotMissionMS.Business.Features.Requests.DTOs;
using RobotMissionMS.Business.Features.Tasks.DTOs;

namespace RobotMissionMS.Api.Contracts;

public sealed record FrontendRequestPreview(bool Valid, string? Error, string Department, string? DepartmentName,
    string ItemCode, string ItemName, string Unit, int Quantity, string Priority, string? Deadline, string? Note,
    string MissionType, string? TypeName, string Floor, string PickupName, int CapPerSlot, IReadOnlyList<FrontendSplit> Parts);
public sealed record FrontendSplit(int Quantity, decimal WeightKg);
public sealed record FrontendRequestDetail(string RequestCode, IReadOnlyList<FrontendTask> Tasks);
public sealed record FrontendTaskQueue(string Filter, IReadOnlyList<FrontendQueueFilter> Filters,
    IReadOnlyList<FrontendTask> Items, FrontendQueueStats Stats, int PendingCount);
public sealed record FrontendQueueFilter(string Key, string Label, int Count);
public sealed record FrontendQueueStats(int Waiting, long OldestWaitSeconds, int Running, int Overdue, int FailedOpen);
public sealed record FrontendTaskAction(FrontendTask Task, bool Changed);
public sealed record FrontendTask(string Id, string? RequestCode, int Part, int Parts, string Type, string TypeName,
    string? ItemCode, string ItemText, int? Quantity, string? Unit, int? CapPerSlot, decimal? WeightKg, string Note,
    string UserNote, string? Department, string? DepartmentName, string Floor, string Priority, string? Deadline,
    bool Late, long WaitedSeconds, FrontendScore? Score, string Status, string StatusLabel, string StatusTone,
    string? RobotId, int? Slot, string FailReason, int FailCount, bool Onboard, IReadOnlyList<string> Actions);
public sealed record FrontendScore(int Level, int Deadline, int Wait, int Requeue, int Total);

public static class FrontendTaskContractMapper
{
    public static FrontendRequestPreview ToFrontendPreview(this RequestPreviewResponse response) => new(true, null,
        response.Department.Code, response.Department.Name, response.Item.Code, response.Item.Name, response.Item.Unit,
        response.Quantity, response.Priority, Clock(response.DeadlineAt), response.Note, response.Item.MissionType,
        response.Item.MissionTypeName, response.Floor, response.PickupLocation.Name, response.Item.MaxQtyPerSlot,
        response.Splits.Select(split => new FrontendSplit(split.Quantity, split.WeightKg)).ToList());

    public static FrontendRequestDetail ToFrontendRequest(this RequestDetailResponse response) => new(response.RequestCode,
        response.Missions.Select((mission, index) => new FrontendTask(mission.MissionCode, response.RequestCode, index + 1,
            response.Missions.Count, mission.MissionType, mission.MissionTypeName, mission.ItemCode, mission.ItemName,
            mission.Quantity, mission.Unit, null, mission.WeightKg, string.Empty, response.Note ?? string.Empty,
            mission.Department.Code, mission.Department.Name, response.Floor, mission.Priority, Clock(mission.DeadlineAt), false,
            0, null, mission.Status, StatusLabel(mission.Status), StatusTone(mission.Status), null, mission.SlotNo,
            string.Empty, 0, false, PendingActions(mission.Status))).ToList());

    public static FrontendTask ToFrontendTask(this TaskQueueItemResponse task, DateTimeOffset now) => new(task.MissionCode,
        task.RequestCode, 1, 1, task.MissionType, task.MissionTypeName, task.ItemCode, task.ItemName ?? task.MissionTypeName,
        task.Quantity, task.Unit, null, task.WeightKg, string.Empty, string.Empty, task.Department, task.DepartmentName,
        task.Floor, task.Priority, Clock(task.DeadlineAt), task.IsOverdue,
        Math.Max(0, (long)(now - task.CreatedAt).TotalSeconds), new FrontendScore(task.PriorityPoints, task.DeadlinePoints,
            task.WaitPoints, task.RedeliveryPoints, task.PriorityScore), task.Status, StatusLabel(task.Status), StatusTone(task.Status),
        null, null, string.Empty, 0, false, PendingActions(task.Status));

    public static FrontendTask ToFrontendTask(this TaskDetailResponse task, DateTimeOffset now) => new(task.MissionCode,
        task.RequestCode, 1, 1, task.MissionType, task.MissionType, task.ItemCode, task.ItemName ?? task.MissionType,
        task.Quantity, null, null, task.WeightKg, task.Note ?? string.Empty, task.Note ?? string.Empty, task.Department,
        task.Department, task.Floor, task.Priority, Clock(task.DeadlineAt), task.DeadlineAt is { } due && due < now,
        Math.Max(0, (long)(now - task.CreatedAt).TotalSeconds), null, task.Status, StatusLabel(task.Status), StatusTone(task.Status),
        task.RobotCode, task.SlotNo, task.FailReason ?? string.Empty, task.FailureCount, false, task.Actions);

    private static IReadOnlyList<string> PendingActions(string status) => status is "PENDING" or "RESCHEDULED" ? ["EDIT", "CANCEL"] : [];
    private static string? Clock(DateTimeOffset? value) => value?.ToLocalTime().ToString("HH:mm");
    private static string StatusLabel(string status) => status switch
    {
        "PENDING" => "Chờ điều phối", "RESCHEDULED" => "Chờ giao lại", "ASSIGNED" => "Đã phát lệnh",
        "IN_PROGRESS" => "Đang thực hiện", "COMPLETED" => "Hoàn thành", "COMPLETED_BY_HUMAN" => "Đã giao tay",
        "DELIVERY_FAILED" => "Giao không thành công", "CANCELLED" => "Đã huỷ", _ => status
    };
    private static string StatusTone(string status) => status switch
    {
        "PENDING" or "RESCHEDULED" => "warn", "ASSIGNED" or "IN_PROGRESS" => "accent",
        "COMPLETED" or "COMPLETED_BY_HUMAN" => "ok", "DELIVERY_FAILED" => "crit", "CANCELLED" => "muted", _ => "muted"
    };
}
