using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Schedules.DTOs;

namespace RobotMissionMS.Api.Contracts;

/// <summary>A row of SC-15, same fields as scheduleDto of the mock. Id is the schedule code (LD-01).</summary>
public sealed record FrontendSchedule(string Id, string Type, string TypeName, string RobotType, bool TypeEnabled, string Floor, string? Robot,
    string Time, string Rec, IReadOnlyList<int> Days, bool On, string Last, IReadOnlyList<string> Stops);

public sealed record FrontendSchedulesResponse(IReadOnlyList<FrontendSchedule> Items);

public sealed record FrontendScheduleMessage(string Message, string Kind);

public sealed record FrontendScheduleChanged(FrontendSchedule Schedule, bool Changed, IReadOnlyList<FrontendScheduleMessage> Messages);

/// <summary>Context the rows need: the robots (schedRobot of engine.js), the low battery mark and the wait of a schedule.</summary>
public sealed record FrontendScheduleContext(IReadOnlyList<RobotListItemResponse> Robots, int LowBattery, int MaxWaitMinutes, DateTime Now);

public static class FrontendScheduleMapper
{
    private static readonly string[] Weekdays = ["", "T2", "T3", "T4", "T5", "T6", "T7", "CN"];

    public static FrontendSchedule ToFrontendSchedule(this ScheduleResponse schedule, FrontendScheduleContext context) => new(
        schedule.Code, schedule.MissionTypeCode, schedule.MissionTypeName, schedule.RobotTypeCode, schedule.MissionTypeActive, schedule.Floor,
        Robot(schedule, context), schedule.RunTime, Rec(schedule.DaysOfWeek), schedule.DaysOfWeek, schedule.IsActive, Last(schedule, context), schedule.Stops);

    public static string Rec(IReadOnlyList<int> days) =>
        days.Count == 7 ? "Hằng ngày" : "Hằng tuần · " + string.Join(", ", days.Order().Select(day => Weekdays[day]));

    /// <summary>schedRobot: a robot of the right type on the floor and not suspended; a free one with enough battery first.</summary>
    public static string? Robot(ScheduleResponse schedule, FrontendScheduleContext context)
    {
        var robots = context.Robots.Where(robot => robot.Floor == schedule.Floor && robot.Type == schedule.RobotTypeCode
            && robot.State != "INACTIVE" && !robot.SuspendRequested).OrderBy(robot => robot.RobotCode).ToList();
        return (robots.FirstOrDefault(robot => robot.IsConnected && robot.State == "AVAILABLE" && robot.Battery >= context.LowBattery) ?? robots.FirstOrDefault())?.RobotCode;
    }

    /// <summary>"07:00 · xong" like the last column of runSchedule; another day carries its date.</summary>
    public static string Last(ScheduleResponse schedule, FrontendScheduleContext context)
    {
        if (schedule.LastRunAt is not { } at) return "—";
        var when = VietnamTime.StartOfDay(at) == VietnamTime.StartOfDay(context.Now) ? VietnamTime.Clock(at) : VietnamTime.Local(at).ToString("dd'/'MM HH':'mm");
        var result = schedule.LastResult switch
        {
            "MISSION_CREATED" => schedule.LastMissionStatus switch
            {
                "COMPLETED" or "COMPLETED_BY_HUMAN" => "xong",
                "CANCELLED" or "DELIVERY_FAILED" => "đã dừng",
                _ => "đang chạy"
            },
            "WAITING_FOR_ROBOT" or "LATE" => $"chờ robot (tối đa {context.MaxWaitMinutes} phút)",
            "FAILED" => schedule.LastFailureReason switch
            {
                "TYPE_DISABLED" => "không chạy (loại nhiệm vụ đang tắt)",
                "NO_STOPS" => "không chạy (tầng chưa có điểm đi qua)",
                _ => "không chạy"
            },
            _ when schedule.LastFailureReason == "EXPIRED" => "không chạy (hết ngày, chưa có robot)",
            _ => "không chạy (đã qua giờ khi nạp dữ liệu mẫu)"
        };
        return $"{when} · {result}";
    }

    /// <summary>saveSched: a floor without a robot of the type still gets the schedule, with a warning.</summary>
    public static IReadOnlyList<FrontendScheduleMessage> CreatedMessages(ScheduleResponse schedule, FrontendScheduleContext context) =>
        context.Robots.Any(robot => robot.Floor == schedule.Floor && robot.Type == schedule.RobotTypeCode) ? []
            : [new($"Tầng {schedule.Floor} chưa có robot {schedule.RobotTypeName.ToLowerInvariant()}, lịch sẽ chờ", "crit")];

    /// <summary>The sentences of runSchedule for "Chạy thử ngay".</summary>
    public static IReadOnlyList<FrontendScheduleMessage> RunMessages(ScheduleWriteResult result, FrontendSchedule schedule) => result.Outcome switch
    {
        ScheduleRunOutcome.Started => [new($"Chạy thử: {result.Robot} bắt đầu {schedule.TypeName.ToLowerInvariant()} {schedule.Floor}", "")],
        ScheduleRunOutcome.Waiting => [new($"Lịch {schedule.Id}: {schedule.Robot ?? "robot"} chưa sẵn sàng, chờ tối đa {result.MaxWaitMinutes} phút", "")],
        ScheduleRunOutcome.TypeDisabled => [new($"Loại “{schedule.TypeName}” đang tắt, lịch {schedule.Id} không chạy", "crit")],
        ScheduleRunOutcome.NoStops => [new($"Lịch {schedule.Id}: tầng {schedule.Floor} chưa có điểm {(schedule.Type == "WASTE_COLLECTION" ? "gom rác" : "hành lang")}", "crit")],
        ScheduleRunOutcome.FloorMaintenance => [new("Tầng đang bảo trì, chưa phát chuyến mới", "crit")],
        ScheduleRunOutcome.NoRoute => [new($"Lịch {schedule.Id}: không có đường tới các điểm đi qua, lịch chờ tối đa {result.MaxWaitMinutes} phút", "crit")],
        ScheduleRunOutcome.MapNotPublished => [new(FrontendProblems.MapNotPublished.Detail, "crit")],
        _ => []
    };
}
