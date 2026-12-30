using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.ChargingSessions.Services;
using RobotMissionMS.Business.Features.Reports.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Robots.Services;

/// <summary>SC-05 and SC-14 by robot code: saveRobot, suspendRobot, resumeRobot, retireRobot, rMaint, rBack and saveRtype of engine.js.</summary>
public interface IRobotAdminService
{
    Task<RobotRef?> FindAsync(string code, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotRef>> CreateAsync(Guid actorUserId, SaveRobotRequest request, DateTime now, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotSaved>> UpdateAsync(Guid actorUserId, string code, SaveRobotRequest request, DateTime now, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotRef>> DeleteAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotRef>> RestoreAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotSuspended>> SuspendAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotRef>> ResumeAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotRef>> MaintenanceAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotRef>> BackToServiceAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>rCharge of engine.js: refuses a suspended robot; a robot in maintenance leaves it (ACTIVATE) and goes to charge.
    /// queue runs in the same transaction, so a refused charge keeps the maintenance.</summary>
    Task<(RobotWriteResult<RobotRef> Check, ChargingSessionCommandResult? Queued)> ChargeAsync(string code, DateTime now,
        Func<Guid, Task<ChargingSessionCommandResult>> queue, CancellationToken cancellationToken = default);
    Task<RobotWriteResult<RobotTypeSaved>> UpdateTypeAsync(Guid actorUserId, string typeCode, SaveRobotTypeRequest request, DateTime now, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, int>> CountByTypeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RetiredRobotResponse>> GetRetiredAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetFreshCodesAsync(CancellationToken cancellationToken = default);
    Task<RobotOverviewResponse?> GetOverviewAsync(string code, bool withToday, DateTime now, CancellationToken cancellationToken = default);
}

public sealed partial class RobotAdminService(RobotMissionDbContext db) : IRobotAdminService
{
    public const int NoteMaxLength = 80;
    private static readonly TripStatus[] Running = [TripStatus.Dispatched, TripStatus.InProgress];
    private static readonly TripStatus[] Busy = [TripStatus.Planned, TripStatus.Dispatched, TripStatus.InProgress];
    private static readonly Dictionary<string, LocationKind> HomeRooms = new()
    {
        ["MED_CART"] = LocationKind.Pharmacy, ["SUPPLY_CART"] = LocationKind.Storage, ["WASTE_CART"] = LocationKind.WasteStation
    };
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");

    [GeneratedRegex("^[A-Z0-9][A-Z0-9_-]{1,19}$")]
    private static partial Regex CodePattern();

    public Task<RobotRef?> FindAsync(string code, CancellationToken cancellationToken = default)
    {
        var value = code.Trim();
        return db.Robots.AsNoTracking().Where(robot => robot.RobotCode == value && robot.DecommissionedAt == null)
            .Select(robot => new RobotRef(robot.Id, robot.RobotCode, robot.Zone.Code)).SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<RobotWriteResult<RobotRef>> CreateAsync(Guid actorUserId, SaveRobotRequest request, DateTime now, CancellationToken cancellationToken = default)
    {
        var code = (request.Id ?? string.Empty).Trim().ToUpperInvariant();
        if (!CodePattern().IsMatch(code)) return RobotWriteResult<RobotRef>.Failure(RobotError.CodeInvalid);
        var retired = await db.Robots.Where(robot => robot.RobotCode == code).Select(robot => (bool?)(robot.DecommissionedAt != null))
            .SingleOrDefaultAsync(cancellationToken);
        if (retired is { } value) return RobotWriteResult<RobotRef>.Failure(value ? RobotError.CodeRetired : RobotError.CodeTaken);

        var type = await db.RobotTypes.SingleOrDefaultAsync(item => item.TypeCode == request.Type, cancellationToken);
        if (type is null) return RobotWriteResult<RobotRef>.Failure(RobotError.TypeNotFound);
        var zone = await db.Zones.SingleOrDefaultAsync(item => item.Code == request.Floor && item.IsActive, cancellationToken);
        if (zone is null) return RobotWriteResult<RobotRef>.Failure(RobotError.FloorNotFound);
        var station = await HomeAsync(type, zone, request.Home, cancellationToken);
        if (station is null) return RobotWriteResult<RobotRef>.Failure(RobotError.HomeInvalid, HomeLabel(type), zone.Code);
        var note = (request.Note ?? string.Empty).Trim();
        if (note.Length > NoteMaxLength) return RobotWriteResult<RobotRef>.Failure(RobotError.NoteTooLong);

        var robot = new Robot
        {
            Id = Guid.NewGuid(), RobotCode = code, RobotTypeId = type.Id, ZoneId = zone.Id, HomeChargingStationId = station.Id,
            State = RobotState.Inactive, AwaitingFirstConnection = true, IsConnected = false, Battery = 100, CreatedAt = now,
            Note = note.Length == 0 ? null : note
        };
        db.Robots.Add(robot);
        Log(actorUserId, now, "ROBOT_CREATED", $"Robot:{code};{type.TypeCode};{zone.Code}");
        await db.SaveChangesAsync(cancellationToken);
        return RobotWriteResult<RobotRef>.Success(new RobotRef(robot.Id, code, zone.Code));
    }

    public async Task<RobotWriteResult<RobotSaved>> UpdateAsync(Guid actorUserId, string code, SaveRobotRequest request, DateTime now, CancellationToken cancellationToken = default)
    {
        var value = code.Trim();
        var robot = await db.Robots.Include(item => item.RobotType).Include(item => item.Zone).Include(item => item.HomeChargingStation!).ThenInclude(item => item.Location)
            .SingleOrDefaultAsync(item => item.RobotCode == value && item.DecommissionedAt == null, cancellationToken);
        if (robot is null) return RobotWriteResult<RobotSaved>.Failure(RobotError.NotFound);

        var type = robot.RobotType;
        var zone = robot.Zone;
        var typeChanged = !string.IsNullOrWhiteSpace(request.Type) && request.Type != type.TypeCode;
        var floorChanged = !string.IsNullOrWhiteSpace(request.Floor) && request.Floor != zone.Code;
        if (typeChanged || floorChanged)
        {
            if (!await IsFreshAsync(robot.Id, cancellationToken)) return RobotWriteResult<RobotSaved>.Failure(RobotError.HasHistory);
            if (typeChanged)
            {
                var newType = await db.RobotTypes.SingleOrDefaultAsync(item => item.TypeCode == request.Type, cancellationToken);
                if (newType is null) return RobotWriteResult<RobotSaved>.Failure(RobotError.TypeNotFound);
                type = newType;
            }
            if (floorChanged)
            {
                var newZone = await db.Zones.SingleOrDefaultAsync(item => item.Code == request.Floor && item.IsActive, cancellationToken);
                if (newZone is null) return RobotWriteResult<RobotSaved>.Failure(RobotError.FloorNotFound);
                zone = newZone;
            }
        }

        var station = await HomeAsync(type, zone, request.Home, cancellationToken);
        if (station is null) return RobotWriteResult<RobotSaved>.Failure(RobotError.HomeInvalid, HomeLabel(type), zone.Code);
        var note = (request.Note ?? string.Empty).Trim();
        if (note.Length > NoteMaxLength) return RobotWriteResult<RobotSaved>.Failure(RobotError.NoteTooLong);

        var changes = new List<string>();
        if (note != (robot.Note ?? string.Empty)) changes.Add("ghi chú");
        if (station.Id != robot.HomeChargingStationId) changes.Add($"trạm {robot.HomeChargingStation?.Location.Name ?? "—"} → {station.Location.Name}");
        if (type.Id != robot.RobotTypeId) changes.Add($"loại → {type.TypeCode}");
        if (zone.Id != robot.ZoneId) changes.Add($"tầng → {zone.Code}");
        var reference = new RobotRef(robot.Id, robot.RobotCode, zone.Code);
        if (changes.Count == 0) return RobotWriteResult<RobotSaved>.Success(new RobotSaved(reference, false));

        robot.Note = note.Length == 0 ? null : note;
        robot.HomeChargingStationId = station.Id;
        robot.RobotTypeId = type.Id;
        robot.ZoneId = zone.Id;
        Log(actorUserId, now, "ROBOT_UPDATED", $"Robot:{robot.RobotCode};{string.Join(", ", changes)}");
        await db.SaveChangesAsync(cancellationToken);
        return RobotWriteResult<RobotSaved>.Success(new RobotSaved(reference, true));
    }

    public Task<RobotWriteResult<RobotRef>> DeleteAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default) =>
        LockedAsync(code, async robot =>
        {
            var blockers = await BlockersAsync(robot, cancellationToken);
            if (blockers.Count > 0) return RobotWriteResult<RobotRef>.Failure(RobotError.InUse, [robot.RobotCode, .. blockers]);

            await StopChargingAsync(robot, now, cancellationToken);
            robot.DecommissionedAt = now;
            robot.SuspendRequestedAt = null;
            robot.AwaitingFirstConnection = false;
            robot.State = RobotState.Inactive;
            Log(actorUserId, now, "ROBOT_DECOMMISSIONED", $"Robot:{robot.RobotCode}");
            return Done(robot);
        }, cancellationToken);

    /// <summary>Takes a retired robot back with its history. Like a new robot it waits for its first state before it works.</summary>
    public async Task<RobotWriteResult<RobotRef>> RestoreAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default)
    {
        var value = code.Trim();
        var id = await db.Robots.AsNoTracking().Where(robot => robot.RobotCode == value).Select(robot => (Guid?)robot.Id).SingleOrDefaultAsync(cancellationToken);
        if (id is null) return RobotWriteResult<RobotRef>.Failure(RobotError.NotFound);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var robot = (await db.LockRobotAsync(id.Value, cancellationToken))!;
        if (robot.DecommissionedAt is null) return RobotWriteResult<RobotRef>.Failure(RobotError.NotRetired, robot.RobotCode);
        var zone = await db.Zones.SingleAsync(item => item.Id == robot.ZoneId, cancellationToken);
        if (!zone.IsActive) return RobotWriteResult<RobotRef>.Failure(RobotError.FloorRetired, zone.Code, robot.RobotCode);

        // Its station may have been removed meanwhile: only robots in the team keep a station from being removed.
        var type = await db.RobotTypes.SingleAsync(item => item.Id == robot.RobotTypeId, cancellationToken);
        var station = await FreeHomeAsync(type, zone, robot.HomeChargingStationId, cancellationToken);
        if (station is null) return RobotWriteResult<RobotRef>.Failure(RobotError.NoHomeLeft, zone.Code, HomeLabel(type), robot.RobotCode);

        robot.HomeChargingStationId = station.Id;
        robot.DecommissionedAt = null;
        robot.SuspendRequestedAt = null;
        robot.State = RobotState.Inactive;
        robot.AwaitingFirstConnection = true;
        robot.IsConnected = false;
        Log(actorUserId, now, "ROBOT_RESTORED", $"Robot:{robot.RobotCode}");
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return RobotWriteResult<RobotRef>.Success(new RobotRef(robot.Id, robot.RobotCode, zone.Code));
    }

    public async Task<RobotWriteResult<RobotSuspended>> SuspendAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default)
    {
        var pending = false;
        var result = await LockedAsync(code, async robot =>
        {
            if (IsSuspended(robot)) return RobotWriteResult<RobotRef>.Failure(RobotError.AlreadySuspended, robot.RobotCode);
            if (robot.State == RobotState.Error || await HasOpenIncidentAsync(robot.Id, cancellationToken))
                return RobotWriteResult<RobotRef>.Failure(RobotError.OpenIncident, robot.RobotCode);
            if (robot.State == RobotState.Maintenance) return RobotWriteResult<RobotRef>.Failure(RobotError.InMaintenanceSuspend, robot.RobotCode);

            robot.SuspendRequestedAt = now;
            pending = !robot.AwaitingFirstConnection && await db.HasRobotWorkAsync(robot.Id, cancellationToken);
            if (!pending) robot.State = RobotState.Inactive;
            Log(actorUserId, now, pending ? "ROBOT_SUSPEND_REQUESTED" : "ROBOT_SUSPENDED", $"Robot:{robot.RobotCode}");
            Command(robot, "SUSPEND", now);
            return Done(robot);
        }, cancellationToken);
        return result.IsSuccess ? RobotWriteResult<RobotSuspended>.Success(new RobotSuspended(result.Response!, pending))
            : RobotWriteResult<RobotSuspended>.Failure(result.Error!.Value, [.. result.Args]);
    }

    public Task<RobotWriteResult<RobotRef>> ResumeAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default) =>
        LockedAsync(code, robot =>
        {
            if (robot.SuspendRequestedAt is null && !IsSuspended(robot))
                return Task.FromResult(RobotWriteResult<RobotRef>.Failure(RobotError.NotSuspended, robot.RobotCode));
            robot.SuspendRequestedAt = null;
            if (robot.State == RobotState.Inactive && !robot.AwaitingFirstConnection) robot.State = RobotState.Available;
            Log(actorUserId, now, "ROBOT_RESUMED", $"Robot:{robot.RobotCode}");
            Command(robot, "ACTIVATE", now);
            return Task.FromResult(Done(robot));
        }, cancellationToken);

    public Task<RobotWriteResult<RobotRef>> MaintenanceAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default) =>
        LockedAsync(code, async robot =>
        {
            if (IsSuspended(robot)) return RobotWriteResult<RobotRef>.Failure(RobotError.Suspended, robot.RobotCode);
            if (robot.State == RobotState.Maintenance) return RobotWriteResult<RobotRef>.Failure(RobotError.AlreadyInMaintenance, robot.RobotCode);
            if (robot.AwaitingFirstConnection) return RobotWriteResult<RobotRef>.Failure(RobotError.Waiting, robot.RobotCode);
            if (robot.State == RobotState.OnTrip || await db.Trips.AnyAsync(trip => trip.RobotId == robot.Id && Busy.Contains(trip.Status), cancellationToken))
                return RobotWriteResult<RobotRef>.Failure(RobotError.OnTrip, robot.RobotCode);

            await StopChargingAsync(robot, now, cancellationToken);
            robot.State = RobotState.Maintenance;
            Log(actorUserId, now, "ROBOT_MAINTENANCE_ENTERED", $"Robot:{robot.RobotCode}");
            Command(robot, "MAINTENANCE", now);
            return Done(robot);
        }, cancellationToken);

    public Task<RobotWriteResult<RobotRef>> BackToServiceAsync(Guid actorUserId, string code, DateTime now, CancellationToken cancellationToken = default) =>
        LockedAsync(code, async robot =>
        {
            if (IsSuspended(robot)) return RobotWriteResult<RobotRef>.Failure(RobotError.SuspendedBack, robot.RobotCode);
            if (robot.State is not (RobotState.Maintenance or RobotState.Error))
                return RobotWriteResult<RobotRef>.Failure(RobotError.NotInMaintenance, robot.RobotCode);
            if (!robot.IsConnected) return RobotWriteResult<RobotRef>.Failure(RobotError.Offline, robot.RobotCode);
            if (await db.Trips.AnyAsync(trip => trip.RobotId == robot.Id && Busy.Contains(trip.Status), cancellationToken))
                return RobotWriteResult<RobotRef>.Failure(RobotError.OnTrip, robot.RobotCode);

            robot.State = RobotState.Available;
            Log(actorUserId, now, "ROBOT_BACK_IN_SERVICE", $"Robot:{robot.RobotCode}");
            Command(robot, "ACTIVATE", now);
            return Done(robot);
        }, cancellationToken);

    public async Task<(RobotWriteResult<RobotRef> Check, ChargingSessionCommandResult? Queued)> ChargeAsync(string code, DateTime now,
        Func<Guid, Task<ChargingSessionCommandResult>> queue, CancellationToken cancellationToken = default)
    {
        if (await FindAsync(code, cancellationToken) is not { } found) return (RobotWriteResult<RobotRef>.Failure(RobotError.NotFound), null);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var robot = await db.LockRobotAsync(found.Id, cancellationToken);
        if (robot is null || robot.DecommissionedAt is not null) return (RobotWriteResult<RobotRef>.Failure(RobotError.NotFound), null);
        if (IsSuspended(robot)) return (RobotWriteResult<RobotRef>.Failure(RobotError.Suspended, robot.RobotCode), null);
        if (robot.State == RobotState.Maintenance && robot.IsConnected)
        {
            robot.State = RobotState.Available;
            Command(robot, "ACTIVATE", now);
            await db.SaveChangesAsync(cancellationToken);
        }
        var queued = await queue(robot.Id);
        if (!queued.IsSuccess) return (RobotWriteResult<RobotRef>.Success(new RobotRef(robot.Id, robot.RobotCode, found.Floor)), queued);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return (RobotWriteResult<RobotRef>.Success(new RobotRef(robot.Id, robot.RobotCode, found.Floor)), queued);
    }

    public async Task<RobotWriteResult<RobotTypeSaved>> UpdateTypeAsync(Guid actorUserId, string typeCode, SaveRobotTypeRequest request, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var type = await db.RobotTypes.SingleOrDefaultAsync(item => item.TypeCode == typeCode, cancellationToken);
        if (type is null) return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeNotFound);
        var name = (request.Name ?? string.Empty).Trim();
        var home = (request.HomeLabel ?? string.Empty).Trim();
        var description = (request.Description ?? string.Empty).Trim();
        if (name.Length == 0) return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeNameRequired);
        if (home.Length == 0) return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeHomeRequired);
        var lower = name.ToLower();
        if (await db.RobotTypes.AnyAsync(item => item.Id != type.Id && item.Name.ToLower() == lower, cancellationToken))
            return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeNameTaken);
        if (request.Speed is not { } speed || speed < 0.1m || speed > 3m) return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeSpeedInvalid);

        var slots = type.Slots;
        if (type.Slots > 0)
        {
            if (request.Slots is not { } wanted || wanted % 1 != 0 || wanted < 1 || wanted > 12)
                return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeSlotsInvalid);
            slots = (int)wanted;
        }
        if (slots < type.Slots)
        {
            var over = await db.Trips.AsNoTracking().Where(trip => trip.Robot.RobotTypeId == type.Id && Running.Contains(trip.Status))
                .Select(trip => new { trip.Robot.RobotCode, Count = trip.Missions.Count(mission => mission.SlotNo != null) })
                .Where(trip => trip.Count > slots).OrderBy(trip => trip.RobotCode).FirstOrDefaultAsync(cancellationToken);
            if (over is not null)
                return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeSlotsInUse, over.RobotCode, Number(over.Count), Number(slots));
            if (await db.DispatchPlanTrips.AnyAsync(trip => trip.Plan.Status == DispatchPlanStatus.Draft && trip.Robot.RobotTypeId == type.Id
                    && trip.Tasks.Count > slots, cancellationToken))
                return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypePlanOverSlots);
        }
        if (request.Payload is not { } payload || payload < 1m || payload > 200m)
            return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypePayloadInvalid);

        var slotKg = type.MaxLoadPerSlotKg ?? 0m;
        if (type.Slots > 0)
        {
            if (request.SlotKg is not { } wantedKg || wantedKg < 0.5m || wantedKg > 50m)
                return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeSlotKgInvalid);
            slotKg = wantedKg;
            if (slots * slotKg > payload)
                return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypePayloadExceeded, Number(slots), Number(slotKg), Number(slots * slotKg), Number(payload));
            var items = await db.Items.AsNoTracking().Where(item => item.IsActive && item.MissionType.RobotTypeId == type.Id && item.KgPerUnit != null)
                .OrderBy(item => item.SortOrder).ThenBy(item => item.Code).ToListAsync(cancellationToken);
            var bad = items.FirstOrDefault(item => item.MaxQtyPerSlot * item.KgPerUnit!.Value > slotKg + 0.000000001m);
            if (bad is not null)
                return RobotWriteResult<RobotTypeSaved>.Failure(RobotError.TypeItemOverSlot, bad.Name, Number(bad.MaxQtyPerSlot), bad.Unit,
                    Kg(bad.KgPerUnit!.Value), Kg(bad.MaxQtyPerSlot * bad.KgPerUnit.Value), Number(slotKg));
        }

        var changes = new List<string>();
        if (payload != type.MaxPayloadKg) changes.Add($"tải trọng {Number(type.MaxPayloadKg ?? 0)} → {Number(payload)}");
        if (slotKg != (type.MaxLoadPerSlotKg ?? 0m)) changes.Add($"tải mỗi ngăn {Number(type.MaxLoadPerSlotKg ?? 0)} → {Number(slotKg)} kg");
        if (name != type.Name) changes.Add($"tên \"{type.Name}\" → \"{name}\"");
        if (slots != type.Slots) changes.Add($"số ngăn {type.Slots} → {slots}");
        if (speed != type.SpeedMs) changes.Add($"tốc độ {Number(type.SpeedMs ?? 0)} → {Number(speed)} m/s");
        if (home != (type.HomeLabel ?? string.Empty)) changes.Add("nơi nghỉ");
        if (description != (type.Description ?? string.Empty)) changes.Add("mô tả");
        if (changes.Count > 0)
        {
            type.Name = name;
            type.Slots = slots;
            type.SpeedMs = speed;
            type.MaxPayloadKg = payload;
            if (type.Slots > 0) type.MaxLoadPerSlotKg = slotKg;
            type.HomeLabel = home;
            type.Description = description.Length == 0 ? null : description;
            Log(actorUserId, now, "ROBOT_TYPE_UPDATED", $"RobotType:{type.TypeCode};{string.Join(", ", changes)}");
            await db.SaveChangesAsync(cancellationToken);
        }
        return RobotWriteResult<RobotTypeSaved>.Success(new RobotTypeSaved(new RobotTypeResponse(type.Id, type.TypeCode, type.Name, type.Slots, type.ColorHex,
            type.Description, type.SlotLengthCm, type.SlotWidthCm, type.SlotHeightCm, type.MaxLoadPerSlotKg, type.MaxPayloadKg, type.SpeedMs, type.HomeStationType)
            { PayloadUnit = type.PayloadUnit, HomeLabel = type.HomeLabel }, changes.Count > 0));
    }

    public async Task<IReadOnlyDictionary<string, int>> CountByTypeAsync(CancellationToken cancellationToken = default) =>
        await db.Robots.AsNoTracking().Where(robot => robot.DecommissionedAt == null).GroupBy(robot => robot.RobotType.TypeCode)
            .Select(group => new { group.Key, Count = group.Count() }).ToDictionaryAsync(group => group.Key, group => group.Count, cancellationToken);

    /// <summary>robotFresh of engine.js: robots without trips or incidents, whose type and floor may still change.</summary>
    public async Task<IReadOnlyList<string>> GetFreshCodesAsync(CancellationToken cancellationToken = default) =>
        await db.Robots.AsNoTracking().Where(robot => robot.DecommissionedAt == null && !db.Trips.Any(trip => trip.RobotId == robot.Id)
                && !db.Alerts.Any(alert => alert.RobotId == robot.Id)).OrderBy(robot => robot.RobotCode).Select(robot => robot.RobotCode)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<RetiredRobotResponse>> GetRetiredAsync(CancellationToken cancellationToken = default)
    {
        var robots = await db.Robots.AsNoTracking().Where(robot => robot.DecommissionedAt != null).OrderBy(robot => robot.DecommissionedAt)
            .Select(robot => new { robot.Id, robot.RobotCode, Type = robot.RobotType.TypeCode, Floor = robot.Zone.Code, At = robot.DecommissionedAt!.Value })
            .ToListAsync(cancellationToken);
        if (robots.Count == 0) return [];
        var targets = robots.SelectMany(robot => new[] { $"Robot:{robot.RobotCode}", $"Robot:{robot.Id:D}" }).ToList();
        var by = (await db.ActivityLogs.AsNoTracking().Where(log => log.Action == "ROBOT_DECOMMISSIONED" && targets.Contains(log.TargetObject))
                .OrderByDescending(log => log.Timestamp).Select(log => new { log.TargetObject, Name = log.User == null ? null : log.User.FullName })
                .ToListAsync(cancellationToken))
            .GroupBy(log => log.TargetObject).ToDictionary(group => group.Key, group => group.First().Name);
        return robots.Select(robot => new RetiredRobotResponse(robot.RobotCode, robot.Type, robot.Floor, robot.At,
            by.GetValueOrDefault($"Robot:{robot.RobotCode}") ?? by.GetValueOrDefault($"Robot:{robot.Id:D}"))).ToList();
    }

    public async Task<RobotOverviewResponse?> GetOverviewAsync(string code, bool withToday, DateTime now, CancellationToken cancellationToken = default)
    {
        var value = code.Trim();
        var robot = await db.Robots.AsNoTracking().Include(item => item.RobotType).Include(item => item.HomeChargingStation!).ThenInclude(item => item.Location)
            .SingleOrDefaultAsync(item => item.RobotCode == value && item.DecommissionedAt == null, cancellationToken);
        if (robot is null) return null;
        var type = robot.RobotType;

        var charging = await db.ChargingSessions.AsNoTracking().Where(session => session.RobotId == robot.Id && session.Status == ChargingSessionStatus.Charging)
            .Select(session => new
            {
                session.ChargingStation.Location.Code, session.ChargingStation.Location.Name, session.ChargingStation.Capacity,
                Used = session.ChargingStation.ChargingSessions.Count(other => other.Status == ChargingSessionStatus.Charging)
            }).FirstOrDefaultAsync(cancellationToken);

        var sessions = await db.ChargingSessions.AsNoTracking().Where(session => session.RobotId == robot.Id).OrderByDescending(session => session.QueuedAt)
            .Take(20).Select(session => session.Id).ToListAsync(cancellationToken);
        var targets = sessions.Select(id => $"ChargingSession:{id:D}").Append($"Robot:{robot.RobotCode}").Append($"Robot:{robot.Id:D}").ToList();
        var prefix = $"Robot:{robot.RobotCode};";
        var events = await db.ActivityLogs.AsNoTracking()
            .Where(log => targets.Contains(log.TargetObject) || log.TargetObject.StartsWith(prefix) || (log.DisplayText != null && log.DisplayText.Contains(robot.RobotCode)))
            .OrderByDescending(log => log.Timestamp).ThenByDescending(log => log.Id).Take(6)
            .Select(log => new RobotEventResponse(log.Timestamp, log.Action, log.DisplayText, log.TargetObject)).ToListAsync(cancellationToken);

        return new RobotOverviewResponse
        {
            Code = robot.RobotCode, Type = type.TypeCode, TypeName = type.Name, TypeSlots = type.Slots, SlotKg = type.MaxLoadPerSlotKg,
            SlotDim = type.SlotLengthCm is { } length && type.SlotWidthCm is { } width && type.SlotHeightCm is { } height ? $"{length} × {width} × {height} cm" : null,
            Speed = type.SpeedMs, Note = robot.Note, HomeCode = robot.HomeChargingStation?.Location.Code, HomeName = robot.HomeChargingStation?.Location.Name,
            ChargingAt = charging is null ? null : new RobotStationResponse(charging.Code, charging.Name, charging.Used, charging.Capacity),
            Events = events, Today = withToday ? await TodayAsync(robot.Id, now, cancellationToken) : null, Blockers = await BlockersAsync(robot, cancellationToken)
        };
    }

    // robotStats of engine.js, the same numbers as SC-23.
    private async Task<RobotTodayResponse> TodayAsync(Guid robotId, DateTime now, CancellationToken cancellationToken)
    {
        var start = VietnamTime.StartOfDay(now);
        var missions = await OperationsMetrics.MissionsAsync(db, OperationsMetrics.OfDay(start, robotId), cancellationToken);
        var work = RobotWork.Of(missions, now);
        var availability = (await OperationsMetrics.AvailabilityAsync(db, [robotId], now, cancellationToken)).GetValueOrDefault(robotId)?.Ratio;
        var incidents = await db.Alerts.AsNoTracking().Where(alert => alert.RobotId == robotId && (alert.CreatedAt >= start || alert.Status != AlertStatus.Resolved))
            .Select(alert => alert.Status).ToListAsync(cancellationToken);
        return new RobotTodayResponse(OperationsMetrics.Score(work, availability), work.Done, work.ByHuman, work.Failed, work.OnTime, work.DeadlineCount, work.LateCount, incidents.Count,
            incidents.Count(status => status != AlertStatus.Resolved));
    }

    private async Task<RobotWriteResult<RobotRef>> LockedAsync(string code, Func<Robot, Task<RobotWriteResult<RobotRef>>> change, CancellationToken cancellationToken)
    {
        if (await FindAsync(code, cancellationToken) is not { } found) return RobotWriteResult<RobotRef>.Failure(RobotError.NotFound);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionWithRetryAsync(cancellationToken) : null;
        var robot = await db.LockRobotAsync(found.Id, cancellationToken);
        if (robot is null || robot.DecommissionedAt is not null) return RobotWriteResult<RobotRef>.Failure(RobotError.NotFound);
        var result = await change(robot);
        if (!result.IsSuccess) return result;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return RobotWriteResult<RobotRef>.Success(result.Response! with { Floor = found.Floor });
    }

    /// <summary>The station the robot had, or the first one of its floor that suits its type.</summary>
    private async Task<ChargingStation?> FreeHomeAsync(RobotType type, Zone zone, Guid? current, CancellationToken cancellationToken)
    {
        var codes = await db.ChargingStations.AsNoTracking().Where(station => station.Location.ZoneId == zone.Id && station.Location.IsActive)
            .OrderByDescending(station => station.Id == current).ThenBy(station => station.Location.Code).Select(station => station.Location.Code)
            .ToListAsync(cancellationToken);
        foreach (var code in codes)
            if (await HomeAsync(type, zone, code, cancellationToken) is { } station) return station;
        return null;
    }

    private async Task<ChargingStation?> HomeAsync(RobotType type, Zone zone, string? home, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(home)) return null;
        var kind = type.HomeStationType == "CLEAN" ? LocationKind.CleanStation : LocationKind.Charger;
        var code = home.Trim();
        var station = await db.ChargingStations.Include(station => station.Location)
            .SingleOrDefaultAsync(station => station.Location.Code == code && station.Location.ZoneId == zone.Id && station.Location.IsActive
                && station.Location.Kind == kind, cancellationToken);
        if (station is null || kind == LocationKind.CleanStation) return station;
        return await RestsInItsRoomAsync(type, station.Location, cancellationToken) ? station : null;
    }

    /// <summary>
    /// Each type rests in the room it works from: medicine in the pharmacy, supplies in the storage, waste in the waste room (hygiene).
    /// A floor whose map does not draw that room has nothing to compare; only the waste room stays closed to the other types.
    /// </summary>
    private async Task<bool> RestsInItsRoomAsync(RobotType type, Location point, CancellationToken cancellationToken)
    {
        if (!HomeRooms.TryGetValue(type.TypeCode, out var own)) return true;
        var kinds = HomeRooms.Values.ToArray();
        var rooms = await db.Locations.AsNoTracking().Where(room => room.ZoneId == point.ZoneId && room.IsActive && kinds.Contains(room.Kind) && room.RectX != null
                && room.RectY != null && room.RectW != null && room.RectH != null)
            .Select(room => new { room.Kind, Left = room.RectX!.Value, Bottom = room.RectY!.Value, Width = room.RectW!.Value, Height = room.RectH!.Value }).ToListAsync(cancellationToken);
        var at = await db.MapNodes.AsNoTracking().Where(node => node.Code == point.MapNodeCode && node.MapVersion.ZoneId == point.ZoneId
                && node.MapVersion.Status == MapVersionStatus.Published)
            .Select(node => new { X = (double)node.CoordX, Y = (double)node.CoordY }).SingleOrDefaultAsync(cancellationToken);
        if (at is null) return true;
        var inside = rooms.Where(room => at.X >= room.Left && at.X <= room.Left + room.Width && at.Y >= room.Bottom && at.Y <= room.Bottom + room.Height)
            .Select(room => room.Kind).ToList();
        return rooms.Any(room => room.Kind == own) ? inside.Contains(own) : !inside.Contains(LocationKind.WasteStation);
    }

    // robotFresh() of engine.js: no task, trip or incident yet.
    // robotBlockers of engine.js: why a robot cannot be deleted now.
    private async Task<List<string>> BlockersAsync(Robot robot, CancellationToken cancellationToken)
    {
        var blockers = new List<string>();
        var trips = await db.Trips.Where(trip => trip.RobotId == robot.Id && Busy.Contains(trip.Status)).Select(trip => trip.Status).ToListAsync(cancellationToken);
        if (trips.Any(Running.Contains) || robot.State is RobotState.OnTrip or RobotState.Error) blockers.Add("đang chạy chuyến");
        if (trips.Contains(TripStatus.Planned)
            || await db.DispatchPlanTrips.AnyAsync(trip => trip.RobotId == robot.Id && trip.Plan.Status == DispatchPlanStatus.Draft, cancellationToken))
            blockers.Add("đang nằm trong kế hoạch chờ phát lệnh");
        if (await HasOpenIncidentAsync(robot.Id, cancellationToken)) blockers.Add("còn sự cố chưa xử lý");
        return blockers;
    }

    private async Task<bool> IsFreshAsync(Guid robotId, CancellationToken cancellationToken) =>
        !await db.Trips.AnyAsync(trip => trip.RobotId == robotId, cancellationToken) && !await db.Alerts.AnyAsync(alert => alert.RobotId == robotId, cancellationToken);

    private Task<bool> HasOpenIncidentAsync(Guid robotId, CancellationToken cancellationToken) =>
        db.Alerts.AnyAsync(alert => alert.RobotId == robotId && alert.Status != AlertStatus.Resolved, cancellationToken);

    private async Task StopChargingAsync(Robot robot, DateTime now, CancellationToken cancellationToken)
    {
        var sessions = await db.ChargingSessions.Where(session => session.RobotId == robot.Id
            && (session.Status == ChargingSessionStatus.Queued || session.Status == ChargingSessionStatus.Charging)).ToListAsync(cancellationToken);
        foreach (var session in sessions)
        {
            session.Status = ChargingSessionStatus.Interrupted;
            session.EndedAt = now;
            session.BatteryAtEnd = robot.Battery;
        }
    }

    private static bool IsSuspended(Robot robot) => robot.SuspendRequestedAt is not null || (robot.State == RobotState.Inactive && !robot.AwaitingFirstConnection);

    // A robot that is offline learns its mode from INIT when it connects again.
    private void Command(Robot robot, string command, DateTime now)
    {
        if (robot.IsConnected) db.RobotCommandOutbox.Add(RobotCommands.Create(robot, command, now));
    }

    private void Log(Guid actorUserId, DateTime now, string action, string target) =>
        db.ActivityLogs.Add(new ActivityLog { UserId = actorUserId, Timestamp = now, Action = action, TargetObject = target });

    private static RobotWriteResult<RobotRef> Done(Robot robot) => RobotWriteResult<RobotRef>.Success(new RobotRef(robot.Id, robot.RobotCode, string.Empty));

    private static string HomeLabel(RobotType type) => type.HomeLabel ?? type.Name;

    private static string Number(decimal value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    // fkg() of engine.js.
    private static string Kg(decimal value) => Math.Round(value, 2).ToString("#,0.##", Vietnamese) + " kg";
}
