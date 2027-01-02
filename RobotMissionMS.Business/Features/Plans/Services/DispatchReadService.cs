using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

public interface IDispatchReadService
{
    /// <summary>Null: the floor does not exist.</summary>
    Task<DispatchBoardResponse?> GetAsync(string floor, CancellationToken cancellationToken = default);
}

/// <summary>The waiting missions come from the database, so an order is on the screen at once; what happens next with them comes from the last choice.</summary>
public sealed class DispatchReadService(RobotMissionDbContext db, DispatchBoard board, TimeProvider? timeProvider = null) : IDispatchReadService
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<DispatchBoardResponse?> GetAsync(string floor, CancellationToken cancellationToken = default)
    {
        var zone = await db.Zones.AsNoTracking().SingleOrDefaultAsync(value => value.Code == floor.Trim(), cancellationToken);
        if (zone is null) return null;
        var now = clock.GetUtcNow().UtcDateTime;
        var pausedBy = zone.DispatchPausedByUserId is { } userId ? await db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.FullName).SingleOrDefaultAsync(cancellationToken) : null;
        string[] keys = ["Scheduler.GatherSeconds", "Scheduler.EarlyMinutes", "Scheduler.GraceSeconds"];
        var settings = await db.SystemSettings.AsNoTracking().Where(setting => keys.Contains(setting.Key)).ToDictionaryAsync(setting => setting.Key, setting => setting.Value, cancellationToken);
        int Setting(string key, int fallback) => settings.TryGetValue(key, out var text) && int.TryParse(text, out var value) ? value : fallback;
        var types = await db.MissionTypes.AsNoTracking().Where(type => type.Mode == MissionMode.Batch).Select(type => type.RobotTypeId).Distinct().ToListAsync(cancellationToken);
        var robots = await db.Robots.AsNoTracking().Include(robot => robot.RobotType).Include(robot => robot.HomeChargingStation!).ThenInclude(station => station.Location)
            .Where(robot => robot.ZoneId == zone.Id && robot.DecommissionedAt == null && types.Contains(robot.RobotTypeId))
            .OrderBy(robot => robot.RobotType.SortOrder).ThenBy(robot => robot.RobotCode).ToListAsync(cancellationToken);
        var missions = await db.Missions.AsNoTracking().Include(mission => mission.MissionType).Include(mission => mission.ToLocation).Include(mission => mission.FromLocation).Include(mission => mission.Item)
            .Where(mission => mission.ZoneId == zone.Id && (mission.Status == MissionStatus.Pending || mission.Status == MissionStatus.Rescheduled)).ToListAsync(cancellationToken);

        var preview = zone.OperationMode == ZoneMode.Normal ? board.Of(zone.Code) : null;
        var codes = robots.ToDictionary(robot => robot.Id, robot => robot.RobotCode);
        // A robot that left since the choice has no next trip any more.
        var next = (preview?.Trips ?? []).Where(trip => codes.ContainsKey(trip.RobotId) && !(trip.Ready && robots.Single(robot => robot.Id == trip.RobotId).State != RobotState.Available))
            .Select(trip => (Trip: trip, Missions: trip.Missions.Select(item => (Plan: item, Mission: missions.FirstOrDefault(mission => mission.Id == item.Id))).Where(item => item.Mission is { HeldAt: null })
                .Select(item => (item.Plan, Mission: item.Mission!)).ToList())).Where(item => item.Missions.Count > 0).ToList();
        var leaving = next.SelectMany(item => item.Missions).Select(item => item.Mission.Id).ToHashSet();
        var working = preview?.AvailableAt ?? new Dictionary<Guid, DateTime>();

        DispatchMissionResponse Show(Mission mission, DateTime? eta, int? late, string? lateReason, Guid? robotId, string? reason) => new(
            mission.MissionCode, mission.ToLocation?.Name, DatabaseNames.Of(mission.Priority), mission.ItemNameSnapshot ?? mission.Item?.Name, mission.Quantity, mission.UnitSnapshot ?? mission.Item?.Unit,
            mission.WeightKgSnapshot ?? 0, mission.Note, Offset(mission.CreatedAt), mission.DeadlineAt is { } due ? Offset(due) : null, mission.DeadlineAt is { } when ? VietnamTime.Due(when, now) : null,
            eta is { } at ? Offset(at) : null, late, lateReason, robotId is { } id ? codes.GetValueOrDefault(id) : null, mission.PinnedRobotId is { } chosen ? codes.GetValueOrDefault(chosen) : null, reason,
            mission.Status == MissionStatus.Rescheduled,
            robots.Where(robot => robot.RobotTypeId == mission.MissionType.RobotTypeId && working.ContainsKey(robot.Id)).Select(robot => robot.RobotCode).ToList());

        var queue = await QueuePriority.LoadAsync(db, cancellationToken);
        var waiting = missions.Where(mission => !leaving.Contains(mission.Id)).OrderByDescending(mission => mission.Priority == MissionPriority.Urgent)
            .ThenByDescending(mission => QueuePriority.Score(mission, queue, now)).ThenBy(mission => mission.CreatedAt).ThenBy(mission => mission.MissionCode)
            .Select(mission =>
            {
                var wait = preview?.Waiting.GetValueOrDefault(mission.Id);
                if (mission.HeldAt is not null) return Show(mission, null, null, null, null, "HELD");
                return wait is null ? Show(mission, null, null, null, null, "NEW")
                    : Show(mission, wait.Reason is WaitReason.NoRobot or WaitReason.NoPickup ? null : wait.Eta, wait.Late, wait.LateReason, wait.RobotId, DatabaseNames.Of(wait.Reason));
            }).ToList();

        return new DispatchBoardResponse(zone.Code, zone.DispatchPausedAt is { } paused ? Offset(paused) : null, pausedBy, zone.OperationMode != ZoneMode.Normal,
            preview?.Source is { } source ? DatabaseNames.Of(source) : null, Setting(keys[0], 15), Setting(keys[1], 10), Setting(keys[2], 300) / 60,
            robots.Select(robot => new DispatchRobotResponse(robot.RobotCode, robot.RobotType.TypeCode, !working.TryGetValue(robot.Id, out var at) ? "OFF"
                : robot.State == RobotState.Available ? "READY" : robot.State == RobotState.Charging || preview!.Trips.Any(trip => trip.RobotId == robot.Id && !trip.Ready) ? "SOON" : "BUSY",
                working.TryGetValue(robot.Id, out var free) ? Offset(free) : null)).ToList(),
            next.Select(item =>
            {
                var robot = robots.Single(value => value.Id == item.Trip.RobotId);
                return new DispatchNextResponse(robot.RobotCode, robot.RobotType.TypeCode, robot.RobotType.Slots, robot.RobotType.MaxPayloadKg ?? 0, item.Missions.Sum(value => value.Mission.WeightKgSnapshot ?? 0),
                    item.Trip.Ready, Offset(item.Trip.LeaveAt), Offset(item.Trip.Back), Math.Round(item.Trip.DistanceM), item.Missions[0].Mission.FromLocation?.Name, robot.HomeChargingStation?.Location.Name,
                    item.Missions.Select(value => Show(value.Mission, value.Plan.Eta, value.Plan.Late, value.Plan.LateReason, robot.Id, null)).ToList());
            }).ToList(), waiting);
    }

    private static DateTimeOffset Offset(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
