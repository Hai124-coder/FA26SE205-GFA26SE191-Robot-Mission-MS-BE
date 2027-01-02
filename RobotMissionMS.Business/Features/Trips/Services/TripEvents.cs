using System.Globalization;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Trips.Services;

/// <summary>Sentences of the operation feed, same words as emit() in engine.js.</summary>
internal static class TripEvents
{
    public const string StopsCompleted = "TRIP_STOPS_COMPLETED";
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");

    /// <summary>What the people on duty are told when the last stop is done: how many missions were delivered, not only that the robot is free.</summary>
    public static string Finished(Trip trip) =>
        $"{trip.Robot.RobotCode} xong chuyến {trip.TripCode}: giao được {trip.Missions.Count(mission => mission.Status is MissionStatus.Completed or MissionStatus.CompletedByHuman)}/{trip.Missions.Count} đơn, đang về trạm";

    public static string NoRecipient(Trip trip, Mission mission, DateTime at)
    {
        var arrived = trip.TripStops.FirstOrDefault(stop => stop.Action == TripStopAction.Drop && stop.LocationId == mission.ToLocationId)?.ArrivedAt;
        return $"Người nhận vắng: chờ {Minutes((int)(at - (arrived ?? at)).TotalSeconds)} mà cảm biến ngăn {mission.SlotNo} vẫn báo còn hàng";
    }

    /// <summary>onboard: missions whose cargo was on the robot before the event was applied. lateAfter: seconds after an appointment that still count as in time.</summary>
    public static IEnumerable<ActivityLog> Describe(TripExecutionEvent input, Trip trip, DateTime at, bool arrivedBefore, IReadOnlyList<Mission> onboard, int lateAfter)
    {
        var robot = trip.Robot.RobotCode;
        var stop = trip.TripStops.SingleOrDefault(value => value.Seq == input.StopSequence);
        var mission = trip.Missions.SingleOrDefault(value => value.Id == input.MissionId);
        switch (input.Type)
        {
            case TripExecutionEventType.Arrived when stop is { Action: TripStopAction.Drop } && !arrivedBefore:
                var waiting = trip.Missions.Where(value => value.ToLocationId == stop.LocationId && value.Status == MissionStatus.InProgress).OrderBy(value => value.SlotNo).ToList();
                if (waiting.Count > 0)
                    yield return Event("TRIP_ARRIVED", "info", $"{robot} tới {stop.Location.Name}, mở {string.Join(", ", waiting.Select(value => $"ngăn {value.SlotNo}"))}, "
                        + $"chờ khoa lấy hàng (tối đa {Minutes(waiting.Max(value => value.MissionType.WaitTimeoutSec))})");
                break;
            case TripExecutionEventType.PickupCompleted when stop is not null && trip.Kind is TripKind.Delivery or TripKind.Reassign:
                var loaded = trip.Missions.Where(value => value.OnboardSince == at).ToList();
                if (loaded.Count > 0 && stop is not null)
                    yield return Event("TRIP_PICKED_UP", "info", $"{robot} đã lấy hàng ở {stop.Location.Name}: {loaded.Count} ngăn, "
                        + $"{loaded.Sum(value => value.WeightKgSnapshot ?? 0).ToString("0.##", Vietnamese)} kg");
                break;
            case TripExecutionEventType.CompartmentEmpty when mission is not null:
                var late = mission.DeadlineAt is { } deadline && at >= deadline.AddSeconds(lateAfter);
                yield return Event("MISSION_DELIVERED", late ? "crit" : "ok", $"{robot} đã giao {mission.ToLocation?.Name} ({mission.MissionCode}): cảm biến ngăn {mission.SlotNo} báo ngăn trống"
                    + (mission.DeadlineAt is not { } due ? "" : late ? $", TRỄ {Math.Ceiling((at - due).TotalMinutes)} phút" : ", đúng giờ hẹn"));
                break;
            case TripExecutionEventType.DeliveryFailed when mission is { OnboardSince: not null }:
                yield return Event("MISSION_DELIVERY_FAILED", "crit", $"{mission.ToLocation?.Name}: {mission.MissionCode} giao không thành công (người nhận vắng). "
                    + $"{robot} khoá ngăn {mission.SlotNo}, giao nốt các điểm còn lại rồi mang hàng về (A1).");
                if (mission.FailCount >= 2)
                    yield return Event("MISSION_REPEATED_FAILURE", "warn", $"{mission.MissionCode} đã giao không thành công {mission.FailCount} lần, hệ thống không tự giao lại (đề xuất A1). Operator gọi khoa trước khi quyết định.");
                break;
            case TripExecutionEventType.StopCompleted when stop is { Action: TripStopAction.Return }:
                var handed = onboard.Where(value => value.ReturnedAt == at).ToList();
                if (handed.Count > 0)
                    yield return Event("MISSION_CARGO_RETURNED", "warn", $"{robot} đã trả {handed.Count} ngăn về {stop.Location.Name} ({string.Join(", ", handed.Select(value => value.MissionCode))}). "
                        + "Operator chọn giao lại hoặc huỷ ở Hàng chờ (A1).");
                if (trip.TripStops.All(value => value.Status is TripStopStatus.Done or TripStopStatus.Skipped))
                    yield return Event(StopsCompleted, "info", $"{robot} xong chuyến {trip.TripCode}, quay về trạm");
                break;
            case TripExecutionEventType.StopCompleted when trip.Kind is TripKind.Delivery or TripKind.Reassign && trip.TripStops.All(value => value.Status is TripStopStatus.Done or TripStopStatus.Skipped):
                yield return Event(StopsCompleted, "info", $"{robot} xong chuyến {trip.TripCode}, quay về trạm");
                break;
            case TripExecutionEventType.Completed:
                var returned = onboard.Where(value => value.ReturnedAt == at).ToList();
                if (returned.Count > 0)
                    yield return Event("MISSION_CARGO_RETURNED", "warn", $"{robot} đã mang {returned.Count} ngăn chưa giao được về trạm ({string.Join(", ", returned.Select(value => value.MissionCode))}). "
                        + "Operator chọn giao lại hoặc huỷ ở Hàng chờ (A1).");
                // Back to charge on its own: the charging session writes the line (CHARGING_SESSION_STARTED).
                if (input.ReportedStatus != "CHARGING") yield return Event("TRIP_ROBOT_READY", "info", $"{robot} đã về trạm, sẵn sàng");
                break;
        }

        ActivityLog Event(string action, string kind, string text) =>
            new() { Timestamp = at, Action = action, TargetObject = $"Trip:{trip.Id:D}", ZoneId = trip.ZoneId, EventKind = kind, DisplayText = text };
    }

    private static string Minutes(int seconds) => $"{seconds / 60}:{seconds % 60:00}";
}
