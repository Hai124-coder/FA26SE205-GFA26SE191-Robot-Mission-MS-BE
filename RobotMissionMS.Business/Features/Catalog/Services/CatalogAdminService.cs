using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Catalog.DTOs;
using RobotMissionMS.Business.Features.Configuration.Services;
using RobotMissionMS.Business.Features.Items.DTOs;
using RobotMissionMS.Business.Features.MissionTypes.DTOs;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Catalog.Services;

/// <summary>Where a mission type picks up on each active floor (pickupOf of engine.js) and how many of its tasks were created today.</summary>
public sealed record MissionTypeUsage(int Today, IReadOnlyDictionary<string, LocationRef?> PickupOf);

public sealed record LocationRef(string Code, string Name);

/// <summary>SC-06 and SC-08 by public code: saveItem, saveMtype, mtypeToggle and saveCfg of engine.js.</summary>
public interface ICatalogAdminService
{
    Task<CatalogWriteResult<ItemSaved>> CreateItemAsync(Guid actorUserId, SaveItemRequest request, DateTime now, CancellationToken cancellationToken = default);
    Task<CatalogWriteResult<ItemSaved>> UpdateItemAsync(Guid actorUserId, string code, SaveItemRequest request, DateTime now, CancellationToken cancellationToken = default);
    Task<CatalogWriteResult<ItemSaved>> SetItemActiveAsync(Guid actorUserId, string code, bool? active, DateTime now, CancellationToken cancellationToken = default);
    Task<CatalogWriteResult<MissionTypeSaved>> UpdateMissionTypeAsync(Guid actorUserId, string code, SaveMissionTypeRequest request, DateTime now,
        CancellationToken cancellationToken = default);
    Task<CatalogWriteResult<MissionTypeSaved>> SetMissionTypeActiveAsync(Guid actorUserId, string code, bool? active, DateTime now,
        CancellationToken cancellationToken = default);
    Task<CatalogWriteResult<ConfigSaved>> UpdateConfigAsync(Guid actorUserId, SaveConfigRequest request, DateTime now, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, MissionTypeUsage>> GetMissionTypeUsageAsync(DateTime now, CancellationToken cancellationToken = default);
}

public sealed partial class CatalogAdminService(RobotMissionDbContext db, IConfigurationService configuration) : ICatalogAdminService
{
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");
    private static readonly MissionStatus[] Open = [MissionStatus.Pending, MissionStatus.Rescheduled, MissionStatus.Assigned, MissionStatus.InProgress];
    private static readonly LocationKind[] PickKinds = [LocationKind.Pharmacy, LocationKind.Storage, LocationKind.Specimen];
    private static readonly (string Code, string Name)[] Priorities = [("NORMAL", "Thường"), ("URGENT", "Khẩn")];

    [GeneratedRegex("^[A-Z0-9][A-Z0-9_-]{1,19}$")]
    private static partial Regex ItemCodePattern();

    public async Task<CatalogWriteResult<ItemSaved>> CreateItemAsync(Guid actorUserId, SaveItemRequest request, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var code = (request.Code ?? string.Empty).Trim().ToUpperInvariant();
        if (!ItemCodePattern().IsMatch(code)) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemCodeInvalid);
        if (await db.Items.AnyAsync(item => item.Code == code, cancellationToken)) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemCodeTaken);
        var type = await db.MissionTypes.Include(value => value.RobotType)
            .SingleOrDefaultAsync(value => value.Code == request.MissionType && value.Mode == MissionMode.Batch, cancellationToken);
        if (type is null) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemTypeInvalid);
        var item = new Item { Id = Guid.NewGuid(), Code = code, MissionTypeId = type.Id, MissionType = type, IsActive = true, Name = string.Empty, Unit = string.Empty,
            CapacityLimitReason = "WEIGHT" };
        var check = await CheckItemAsync(item, type.RobotType, request, cancellationToken);
        if (check is not null) return check;
        Apply(item, request);
        item.SortOrder = await db.Items.Where(value => value.MissionTypeId == type.Id).MaxAsync(value => (int?)value.SortOrder, cancellationToken) + 1 ?? 1000;
        db.Items.Add(item);
        Log(actorUserId, now, "ITEM_CREATED", $"Item:{code}", $"{code} · {item.Name} · {type.Name}");
        await db.SaveChangesAsync(cancellationToken);
        return CatalogWriteResult<ItemSaved>.Success(new ItemSaved(ToItemResponse(item, type), true));
    }

    public async Task<CatalogWriteResult<ItemSaved>> UpdateItemAsync(Guid actorUserId, string code, SaveItemRequest request, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var item = await FindItemAsync(code, cancellationToken);
        if (item is null) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemNotFound);
        var check = await CheckItemAsync(item, item.MissionType.RobotType, request, cancellationToken);
        if (check is not null) return check;

        var name = Text(request.Name);
        var unit = Text(request.Unit);
        var pack = Text(request.Pack);
        var limit = Text(request.LimitedBy);
        var kg = request.Kg!.Value;
        var cap = (int)request.CapPerSlot!.Value;
        var changes = new List<string>();
        if (name != item.Name) changes.Add($"tên → \"{name}\"");
        if (unit != item.Unit) changes.Add($"đơn vị → {unit}");
        if (kg != item.KgPerUnit) changes.Add($"khối lượng {Number(item.KgPerUnit ?? 0)} → {Number(kg)} kg");
        if (cap != item.MaxQtyPerSlot) changes.Add($"tối đa mỗi ngăn {item.MaxQtyPerSlot} → {cap}");
        if (pack != (item.Packaging ?? string.Empty)) changes.Add("quy cách");
        if (limit != (item.CapacityLimitNote ?? string.Empty)) changes.Add("giới hạn");
        if (changes.Count > 0)
        {
            Apply(item, request);
            Log(actorUserId, now, "ITEM_UPDATED", $"Item:{item.Code}", $"{item.Code} · {string.Join(", ", changes)}");
            await db.SaveChangesAsync(cancellationToken);
        }
        return CatalogWriteResult<ItemSaved>.Success(new ItemSaved(ToItemResponse(item, item.MissionType), changes.Count > 0));
    }

    public async Task<CatalogWriteResult<ItemSaved>> SetItemActiveAsync(Guid actorUserId, string code, bool? active, DateTime now,
        CancellationToken cancellationToken = default)
    {
        if (active is not { } value) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.InvalidRequest);
        var item = await FindItemAsync(code, cancellationToken);
        if (item is null) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemNotFound);
        var changed = item.IsActive != value;
        if (changed)
        {
            item.IsActive = value;
            Log(actorUserId, now, value ? "ITEM_ENABLED" : "ITEM_DISABLED", $"Item:{item.Code}", $"{item.Code} · {item.Name}");
            await db.SaveChangesAsync(cancellationToken);
        }
        return CatalogWriteResult<ItemSaved>.Success(new ItemSaved(ToItemResponse(item, item.MissionType), changed));
    }

    public async Task<CatalogWriteResult<MissionTypeSaved>> UpdateMissionTypeAsync(Guid actorUserId, string code, SaveMissionTypeRequest request, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var type = await db.MissionTypes.Include(value => value.RobotType).SingleOrDefaultAsync(value => value.Code == code, cancellationToken);
        if (type is null) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeNotFound);
        var name = Text(request.Name);
        var description = Text(request.Description);
        if (name.Length == 0) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeNameRequired);
        if (name.Length > 40 || description.Length > 100) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.InvalidRequest);
        var lower = name.ToLower();
        if (await db.MissionTypes.AnyAsync(value => value.Id != type.Id && value.Name.ToLower() == lower, cancellationToken))
            return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeNameTaken);
        var batch = type.Mode == MissionMode.Batch;
        var robot = await db.RobotTypes.SingleOrDefaultAsync(value => value.TypeCode == request.RobotType, cancellationToken);
        if (robot is null || !batch && robot.Slots > 0) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeRobotRequired);
        var robotChanged = robot.Id != type.RobotTypeId;
        if (robotChanged)
        {
            var open = await OpenTasksAsync(type.Id, cancellationToken);
            if (open > 0) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeRobotInUse, open.ToString(CultureInfo.InvariantCulture));
        }

        var changes = new List<string>();
        if (name != type.Name) changes.Add($"tên \"{type.Name}\" → \"{name}\"");
        if (robotChanged) changes.Add($"robot {type.RobotType.TypeCode} → {robot.TypeCode}");
        if (description != (type.Description ?? string.Empty)) changes.Add("mô tả");

        var current = await db.MissionTypePickupLocations.Where(value => value.MissionTypeId == type.Id && value.Zone.IsActive)
            .Include(value => value.Zone).Include(value => value.Location).ToListAsync(cancellationToken);
        var wanted = new List<Location>();
        var timeout = type.WaitTimeoutSec;
        if (batch)
        {
            var floors = await db.Zones.AsNoTracking().Where(zone => zone.IsActive).ToListAsync(cancellationToken);
            foreach (var floor in floors.OrderBy(zone => zone.Code, StringComparer.Ordinal))
            {
                var wantedCode = request.Pickups?.GetValueOrDefault(floor.Code)?.Trim();
                if (string.IsNullOrEmpty(wantedCode)) continue;
                var location = await db.Locations.SingleOrDefaultAsync(value => value.Code == wantedCode && value.ZoneId == floor.Id && value.IsActive
                    && PickKinds.Contains(value.Kind), cancellationToken);
                if (location is null) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypePickupFloor);
                wanted.Add(location);
            }
            var had = current.Select(value => $"{value.Zone.Code}:{value.Location.Code}").Order(StringComparer.Ordinal);
            var chosen = wanted.Select(value => $"{floors.Single(zone => zone.Id == value.ZoneId).Code}:{value.Code}").Order(StringComparer.Ordinal);
            if (!had.SequenceEqual(chosen)) changes.Add("điểm lấy hàng");

            if (request.ConfirmTimeout is not { } seconds || Math.Round(seconds, MidpointRounding.AwayFromZero) is var rounded && (rounded < 30 || rounded > 1800))
                return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeTimeoutInvalid);
            timeout = (int)Math.Round(seconds, MidpointRounding.AwayFromZero);
            if (timeout != type.WaitTimeoutSec) changes.Add($"thời gian chờ {type.WaitTimeoutSec} → {timeout} s");

            if (robotChanged)
            {
                if (robot.Slots == 0 || robot.MaxLoadPerSlotKg is not { } slotKg)
                    return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeRobotNoSlots, robot.Name);
                var bad = await db.Items.AsNoTracking().Where(item => item.MissionTypeId == type.Id && item.KgPerUnit != null)
                    .OrderBy(item => item.SortOrder).ThenBy(item => item.Code).ToListAsync(cancellationToken);
                var over = bad.FirstOrDefault(item => item.MaxQtyPerSlot * item.KgPerUnit!.Value > slotKg + 0.000000001m);
                if (over is not null)
                    return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeItemOverSlot, over.Name, Kg(over.MaxQtyPerSlot * over.KgPerUnit!.Value),
                        Number(slotKg), robot.Name);
            }
        }

        if (changes.Count > 0)
        {
            type.Name = name;
            type.RobotTypeId = robot.Id;
            type.RobotType = robot;
            type.Description = description.Length == 0 ? null : description;
            if (batch)
            {
                type.WaitTimeoutSec = timeout;
                db.MissionTypePickupLocations.RemoveRange(current);
                foreach (var location in wanted)
                    db.MissionTypePickupLocations.Add(new MissionTypePickupLocation
                    {
                        Id = Guid.NewGuid(), MissionTypeId = type.Id, ZoneId = location.ZoneId, LocationId = location.Id, CreatedAt = now, UpdatedAt = now,
                        UpdatedByUserId = actorUserId
                    });
            }
            Log(actorUserId, now, "MISSION_TYPE_UPDATED", $"MissionType:{type.Code}", $"{type.Name} · {string.Join(", ", changes)}");
            await db.SaveChangesAsync(cancellationToken);
        }
        return CatalogWriteResult<MissionTypeSaved>.Success(new MissionTypeSaved(await TypeResponseAsync(type.Id, cancellationToken), changes.Count > 0));
    }

    public async Task<CatalogWriteResult<MissionTypeSaved>> SetMissionTypeActiveAsync(Guid actorUserId, string code, bool? active, DateTime now,
        CancellationToken cancellationToken = default)
    {
        if (active is not { } value) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.InvalidRequest);
        var type = await db.MissionTypes.SingleOrDefaultAsync(item => item.Code == code, cancellationToken);
        if (type is null) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeNotFound);
        var schedules = 0;
        var changed = type.IsActive != value;
        if (changed)
        {
            if (!value)
            {
                var open = await OpenTasksAsync(type.Id, cancellationToken);
                if (open > 0) return CatalogWriteResult<MissionTypeSaved>.Failure(CatalogError.TypeActiveWork, type.Name, open.ToString(CultureInfo.InvariantCulture));
                schedules = await db.MissionSchedules.CountAsync(schedule => schedule.MissionTypeId == type.Id && schedule.DeletedAt == null, cancellationToken);
            }
            type.IsActive = value;
            Log(actorUserId, now, value ? "MISSION_TYPE_ENABLED" : "MISSION_TYPE_DISABLED", $"MissionType:{type.Code}",
                type.Name + (schedules > 0 ? $" · {schedules} lịch định kỳ sẽ không chạy" : string.Empty));
            await db.SaveChangesAsync(cancellationToken);
        }
        return CatalogWriteResult<MissionTypeSaved>.Success(new MissionTypeSaved(await TypeResponseAsync(type.Id, cancellationToken), changed, schedules));
    }

    public async Task<CatalogWriteResult<ConfigSaved>> UpdateConfigAsync(Guid actorUserId, SaveConfigRequest request, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var limits = new (string Key, decimal? Value, int Min, int Max, string Name)[]
        {
            ("stopProd", request.StopProd, 5, 600, "Thời gian dừng khi vận hành"), ("lowBat", request.LowBat, 5, 60, "Ngưỡng pin thấp"),
            ("schedWait", request.SchedWait, 1, 120, "Thời gian chờ của lịch"), ("timeout", request.Timeout, 2, 120, "Thời gian mất kết nối"),
            ("early", request.Early, 0, 60, "Số phút tới sớm nhất trước giờ hẹn"), ("late", request.Late, 0, 60, "Số phút tới trễ nhất sau giờ hẹn"),
            ("gather", request.Gather, 0, 120, "Thời gian robot rảnh chờ gom đơn")
        };
        foreach (var (_, value, min, max, name) in limits)
            if (value is not { } number || number % 1 != 0 || number < min || number > max)
                return CatalogWriteResult<ConfigSaved>.Failure(CatalogError.ConfigRange, name, Number(min), Number(max));
        var levels = Priorities.Select(priority => request.Levels?.GetValueOrDefault(priority.Code)).ToArray();
        if (levels.Any(value => value is not { } number || number % 1 != 0 || number < 0 || number > 200))
            return CatalogWriteResult<ConfigSaved>.Failure(CatalogError.ConfigLevelsRange);
        if (!(levels[0] < levels[1])) return CatalogWriteResult<ConfigSaved>.Failure(CatalogError.ConfigLevelsOrder);
        var weights = Priorities.Select(priority => request.W?.GetValueOrDefault(priority.Code)).ToArray();
        if (weights.Any(value => value is not { } number || number % 1 != 0 || number < 1 || number > 50))
            return CatalogWriteResult<ConfigSaved>.Failure(CatalogError.ConfigWeightsRange);
        if (!(weights[0] <= weights[1])) return CatalogWriteResult<ConfigSaved>.Failure(CatalogError.ConfigWeightsOrder);
        if (request.Beta is not { } beta || beta < 0 || beta > 1) return CatalogWriteResult<ConfigSaved>.Failure(CatalogError.ConfigBetaRange);

        var old = await configuration.GetAsync(cancellationToken);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var changes = new List<string>();
        void Set(string label, decimal before, decimal after, params string[] keys)
        {
            if (before == after) return;
            changes.Add($"{label} {Number(before)} → {Number(after)}");
            foreach (var key in keys) values[key] = Number(after);
        }
        Set("dừng vận hành", old.PickupLoadingSeconds, request.StopProd!.Value, "Pickup.LoadingSeconds");
        Set("pin thấp", old.WarningBatteryPercent, request.LowBat!.Value, "Battery.WarningPercent", "Battery.MinDispatchPercent");
        Set("chờ lịch", old.ScheduleMaxWaitMinutes, request.SchedWait!.Value, "Schedule.MaxWaitMinutes");
        Set("mất kết nối", old.HeartbeatTimeoutSeconds, request.Timeout!.Value, "Robot.HeartbeatTimeoutSeconds");
        decimal[] oldLevels = [old.NormalPriorityPoints, old.UrgentPriorityPoints];
        decimal[] oldWeights = [old.SchedulerNormalWeight, old.SchedulerUrgentWeight];
        string[] levelKeys = ["Queue.NormalPriority", "Queue.UrgentPriority"];
        string[] weightKeys = ["Scheduler.NormalWeight", "Scheduler.UrgentWeight"];
        for (var index = 0; index < Priorities.Length; index++)
        {
            Set($"mức {Priorities[index].Name}", oldLevels[index], levels[index]!.Value, levelKeys[index]);
            Set($"trọng số AI {Priorities[index].Name}", oldWeights[index], weights[index]!.Value, weightKeys[index]);
        }
        Set("β", old.SchedulerDistanceBeta, beta, "Scheduler.DistanceBeta");
        Set("tới sớm nhất trước giờ hẹn (phút)", old.SchedulerEarlyMinutes, request.Early!.Value, "Scheduler.EarlyMinutes");
        if (old.SchedulerGraceSeconds != request.Late!.Value * 60)
        {
            changes.Add($"tới trễ nhất sau giờ hẹn (phút) {Number(old.SchedulerGraceSeconds / 60m)} → {Number(request.Late.Value)}");
            values["Scheduler.GraceSeconds"] = Number(request.Late.Value * 60);
        }
        Set("chờ gom đơn (giây)", old.SchedulerGatherSeconds, request.Gather!.Value, "Scheduler.GatherSeconds");
        if (values.Count == 0) return CatalogWriteResult<ConfigSaved>.Success(new ConfigSaved(old, false));

        await db.RetryOnConflictAsync(() => SaveConfigAsync(actorUserId, now, values, changes, cancellationToken), cancellationToken);
        return CatalogWriteResult<ConfigSaved>.Success(new ConfigSaved(await configuration.GetAsync(cancellationToken), true));
    }

    private async Task SaveConfigAsync(Guid actorUserId, DateTime now, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> changes, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionWithRetryAsync(IsolationLevel.Serializable, cancellationToken);
        var keys = values.Keys.ToList();
        var settings = await db.SystemSettings.Where(setting => keys.Contains(setting.Key)).ToListAsync(cancellationToken);
        if (settings.Count != keys.Count) throw new InvalidOperationException("One or more required system settings are missing.");
        foreach (var setting in settings)
        {
            setting.Value = values[setting.Key];
            setting.UpdatedAt = now;
            setting.UpdatedByUserId = actorUserId;
        }
        Log(actorUserId, now, "SYSTEM_CONFIGURATION_UPDATED", "SystemSettings", string.Join("; ", changes));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, MissionTypeUsage>> GetMissionTypeUsageAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        var start = VietnamTime.StartOfDay(now);
        var types = await db.MissionTypes.AsNoTracking().Select(type => new { type.Id, type.Code, type.PickupKind,
            Today = db.Missions.Count(mission => mission.MissionTypeId == type.Id && mission.CreatedAt >= start) }).ToListAsync(cancellationToken);
        var floors = await db.Zones.AsNoTracking().Where(zone => zone.IsActive).Select(zone => new { zone.Id, zone.Code }).ToListAsync(cancellationToken);
        var locations = await db.Locations.AsNoTracking().Where(location => location.IsActive && PickKinds.Contains(location.Kind))
            .OrderBy(location => location.Code).Select(location => new { location.Id, location.ZoneId, location.Kind, location.Code, location.Name })
            .ToListAsync(cancellationToken);
        var overrides = await db.MissionTypePickupLocations.AsNoTracking()
            .Select(value => new { value.MissionTypeId, value.ZoneId, value.LocationId }).ToListAsync(cancellationToken);
        return types.ToDictionary(type => type.Code, type => new MissionTypeUsage(type.Today, floors.ToDictionary(floor => floor.Code, floor =>
        {
            if (type.PickupKind is null) return null;
            var chosen = overrides.FirstOrDefault(value => value.MissionTypeId == type.Id && value.ZoneId == floor.Id);
            var location = locations.FirstOrDefault(value => value.Id == chosen?.LocationId && value.ZoneId == floor.Id)
                ?? locations.FirstOrDefault(value => value.ZoneId == floor.Id && value.Kind == type.PickupKind);
            return location is null ? null : new LocationRef(location.Code, location.Name);
        })));
    }

    private async Task<CatalogWriteResult<ItemSaved>?> CheckItemAsync(Item item, RobotType robot, SaveItemRequest request, CancellationToken cancellationToken)
    {
        var name = Text(request.Name);
        var unit = Text(request.Unit);
        if (name.Length == 0) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemNameRequired);
        if (unit.Length == 0) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemUnitRequired);
        if (name.Length > 50 || unit.Length > 12 || Text(request.Pack).Length > 60 || Text(request.LimitedBy).Length > 40)
            return CatalogWriteResult<ItemSaved>.Failure(CatalogError.InvalidRequest);
        var lower = name.ToLower();
        if (await db.Items.AnyAsync(value => value.Id != item.Id && value.Name.ToLower() == lower, cancellationToken))
            return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemNameTaken);
        if (request.Kg is not { } kg || kg <= 0 || kg > 30) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemKgInvalid);
        if (request.CapPerSlot is not { } cap || cap % 1 != 0 || cap < 1 || cap > 500) return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemCapInvalid);
        var slotKg = robot.MaxLoadPerSlotKg ?? 0m;
        if (cap * kg > slotKg + 0.000000001m)
            return CatalogWriteResult<ItemSaved>.Failure(CatalogError.ItemOverSlot, Number(cap), unit, Kg(kg), Kg(cap * kg), Number(slotKg), robot.Name,
                Number(kg > 0 ? Math.Floor(slotKg / kg + 0.000000001m) : 0));
        return null;
    }

    private static void Apply(Item item, SaveItemRequest request)
    {
        item.Name = Text(request.Name);
        item.Unit = Text(request.Unit);
        item.Packaging = Text(request.Pack) is { Length: > 0 } pack ? pack : null;
        item.KgPerUnit = request.Kg;
        item.MaxQtyPerSlot = (int)request.CapPerSlot!.Value;
        item.CapacityLimitNote = Text(request.LimitedBy) is { Length: > 0 } limit ? limit : null;
        item.CapacityLimitReason = Reason(item.CapacityLimitNote) ?? item.CapacityLimitReason;
    }

    // CapacityLimitReason keeps the kind of limit the note names; a free note keeps the kind it had.
    private static string? Reason(string? note) => note is null ? null
        : note.Contains("thể tích", StringComparison.OrdinalIgnoreCase) ? "VOLUME"
        : note.Contains("khối lượng", StringComparison.OrdinalIgnoreCase) ? "WEIGHT"
        : note.Contains("quy định", StringComparison.OrdinalIgnoreCase) ? "POLICY" : null;

    private Task<Item?> FindItemAsync(string code, CancellationToken cancellationToken) => db.Items.Include(item => item.MissionType).ThenInclude(type => type.RobotType)
        .SingleOrDefaultAsync(item => item.Code == code, cancellationToken);

    private Task<int> OpenTasksAsync(Guid typeId, CancellationToken cancellationToken) =>
        db.Missions.CountAsync(mission => mission.MissionTypeId == typeId && Open.Contains(mission.Status), cancellationToken);

    private async Task<MissionTypeResponse> TypeResponseAsync(Guid id, CancellationToken cancellationToken)
    {
        var type = await db.MissionTypes.AsNoTracking().Include(value => value.RobotType).SingleAsync(value => value.Id == id, cancellationToken);
        var pickups = await db.MissionTypePickupLocations.AsNoTracking().Where(value => value.MissionTypeId == id)
            .Select(value => new MissionTypePickupLocationResponse { Floor = value.Zone.Code, LocationCode = value.Location.Code, LocationName = value.Location.Name })
            .ToListAsync(cancellationToken);
        return new MissionTypeResponse
        {
            Id = type.Id, Code = type.Code, Name = type.Name, RobotType = type.RobotType.TypeCode, RobotTypeName = type.RobotType.Name,
            Mode = type.Mode == MissionMode.Batch ? "BATCH" : "SCHEDULE", Description = type.Description, UsesSlotSensor = type.UsesSlotSensor,
            DepartDelaySeconds = type.DepartDelaySec, WaitTimeoutSeconds = type.WaitTimeoutSec, BasePriority = type.BasePriority, IsActive = type.IsActive,
            MaxLoadPerSlotKg = type.RobotType.MaxLoadPerSlotKg, PickupLocations = pickups.OrderBy(value => value.Floor, StringComparer.Ordinal).ToList()
        };
    }

    private static ItemResponse ToItemResponse(Item item, MissionType type) => new()
    {
        Id = item.Id, Code = item.Code, Name = item.Name, MissionType = type.Code, MissionTypeName = type.Name, Unit = item.Unit,
        MaxQtyPerSlot = item.MaxQtyPerSlot, Description = item.Description, Packaging = item.Packaging, KgPerUnit = item.KgPerUnit,
        CapacityLimitReason = item.CapacityLimitReason, CapacityLimitNote = item.CapacityLimitNote, MaxLoadPerSlotKg = type.RobotType.MaxLoadPerSlotKg,
        MissionTypeIsActive = type.IsActive, IsActive = item.IsActive
    };

    private void Log(Guid actorUserId, DateTime now, string action, string target, string text) =>
        db.ActivityLogs.Add(new ActivityLog { UserId = actorUserId, Timestamp = now, Action = action, TargetObject = target, DisplayText = text });

    private static string Text(string? value) => (value ?? string.Empty).Trim();
    private static string Number(decimal value) => value.ToString("0.##########", CultureInfo.InvariantCulture);

    // fkg() of engine.js.
    private static string Kg(decimal value) => Math.Round(value, 2).ToString("#,0.##", Vietnamese) + " kg";
}
