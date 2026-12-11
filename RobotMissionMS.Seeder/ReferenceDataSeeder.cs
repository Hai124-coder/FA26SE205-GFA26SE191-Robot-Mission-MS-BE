using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Seeder;

/// <summary>
/// Adds missing rows and fills NULL columns. A value that differs from the catalogue is never overwritten:
/// it is reported as a warning (corrections of old seed data live in migration 022).
/// </summary>
public sealed class ReferenceDataSeeder(RobotMissionDbContext db, string? defaultPassword)
{
    private readonly Dictionary<string, (int Added, int Skipped)> counts = new();
    private int filled;

    public async Task RunAsync()
    {
        foreach (var name in new[] { "ADMIN", "OPERATOR", "SUPERVISOR" })
            await EnsureAsync(new Role { Id = Guid.NewGuid(), Name = name, Description = ReferenceCatalog.Marker }, x => x.Name, name);

        var robotTypes = new Dictionary<string, RobotType>();
        foreach (var spec in ReferenceCatalog.RobotTypes)
        {
            var type = await EnsureAsync(new RobotType { Id = Guid.NewGuid(), TypeCode = spec.Code, Name = spec.Name, Slots = spec.Slots,
                ColorHex = spec.ColorHex, Description = spec.Description, SlotLengthCm = spec.LengthCm, SlotWidthCm = spec.WidthCm,
                SlotHeightCm = spec.HeightCm, SlotLiters = spec.SlotLiters, MaxLoadPerSlotKg = spec.SlotKg, MaxPayloadKg = spec.Payload,
                PayloadUnit = spec.PayloadUnit, SpeedMs = spec.Speed, HomeStationType = spec.StationType, HomeLabel = spec.HomeLabel,
                SortOrder = Array.IndexOf(ReferenceCatalog.RobotTypes, spec) + 1 }, x => x.TypeCode, spec.Code);
            type.SlotLengthCm = Fill(type.SlotLengthCm, spec.LengthCm, spec.Code, "SlotLengthCm");
            type.SlotWidthCm = Fill(type.SlotWidthCm, spec.WidthCm, spec.Code, "SlotWidthCm");
            type.SlotHeightCm = Fill(type.SlotHeightCm, spec.HeightCm, spec.Code, "SlotHeightCm");
            type.SlotLiters = Fill(type.SlotLiters, spec.SlotLiters, spec.Code, "SlotLiters");
            type.MaxLoadPerSlotKg = Fill(type.MaxLoadPerSlotKg, spec.SlotKg, spec.Code, "MaxLoadPerSlotKg");
            type.MaxPayloadKg = Fill(type.MaxPayloadKg, spec.Payload, spec.Code, "MaxPayloadKg");
            type.SpeedMs = Fill(type.SpeedMs, spec.Speed, spec.Code, "SpeedMs");
            type.HomeStationType = Fill(type.HomeStationType, spec.StationType, spec.Code, "HomeStationType");
            type.HomeLabel = Fill(type.HomeLabel, spec.HomeLabel, spec.Code, "HomeLabel");
            Compare(type.Name, spec.Name, spec.Code, "Name");
            Compare(type.Description, spec.Description, spec.Code, "Description");
            Compare(type.Slots, spec.Slots, spec.Code, "Slots");
            Compare(type.PayloadUnit, spec.PayloadUnit, spec.Code, "PayloadUnit");
            robotTypes[spec.Code] = type;
        }

        var missions = new Dictionary<string, MissionType>();
        foreach (var spec in ReferenceCatalog.MissionTypes)
        {
            var batch = spec.Pickup is not null;
            var mode = batch ? MissionMode.Batch : MissionMode.Schedule;
            var mission = await EnsureAsync(new MissionType { Id = Guid.NewGuid(), Code = spec.Code, Name = spec.Name,
                RobotTypeId = robotTypes[spec.Robot].Id, Mode = mode, PickupKind = spec.Pickup, UsesSlotSensor = batch,
                DepartDelaySec = batch ? 15 : 0, WaitTimeoutSec = spec.WaitSeconds, BasePriority = 10, IsActive = true,
                Description = spec.Description, SortOrder = Array.IndexOf(ReferenceCatalog.MissionTypes, spec) + 1 }, x => x.Code, spec.Code);
            Require(mission.RobotTypeId == robotTypes[spec.Robot].Id && mission.Mode == mode && mission.PickupKind == spec.Pickup,
                $"Mission type {spec.Code} has incompatible relationships.");
            mission.Description = Fill(mission.Description, spec.Description, spec.Code, "Description");
            Compare(mission.Name, spec.Name, spec.Code, "Name");
            Compare(mission.UsesSlotSensor, batch, spec.Code, "UsesSlotSensor");
            Compare(mission.DepartDelaySec, batch ? 15 : 0, spec.Code, "DepartDelaySec");
            Compare(mission.WaitTimeoutSec, spec.WaitSeconds, spec.Code, "WaitTimeoutSec");
            Compare(mission.IsActive, true, spec.Code, "IsActive");
            missions[spec.Code] = mission;
        }

        foreach (var spec in ReferenceCatalog.Items)
        {
            var item = await EnsureAsync(new Item { Id = Guid.NewGuid(), Code = spec.Code, Name = spec.Name, MissionTypeId = missions[spec.Mission].Id,
                Unit = spec.Unit, MaxQtyPerSlot = spec.Capacity, IsActive = true, Description = ReferenceCatalog.Marker, Packaging = spec.Packaging,
                KgPerUnit = spec.Kg, CapacityLimitReason = spec.LimitReason, CapacityLimitNote = spec.LimitNote,
                SortOrder = Array.IndexOf(ReferenceCatalog.Items, spec) + 1 }, x => x.Code, spec.Code);
            Require(item.MissionTypeId == missions[spec.Mission].Id, $"Item {spec.Code} belongs to a different mission type.");
            item.Packaging = Fill(item.Packaging, spec.Packaging, spec.Code, "Packaging");
            item.KgPerUnit = Fill(item.KgPerUnit, spec.Kg, spec.Code, "KgPerUnit");
            item.CapacityLimitReason = Fill(item.CapacityLimitReason, spec.LimitReason, spec.Code, "CapacityLimitReason");
            item.CapacityLimitNote = Fill(item.CapacityLimitNote, spec.LimitNote, spec.Code, "CapacityLimitNote");
            Compare(item.Name, spec.Name, spec.Code, "Name");
            Compare(item.Unit, spec.Unit, spec.Code, "Unit");
            Compare(item.MaxQtyPerSlot, spec.Capacity, spec.Code, "MaxQtyPerSlot");
            Compare(item.IsActive, true, spec.Code, "IsActive");
            var slotKg = ReferenceCatalog.RobotTypes.Single(x => x.Code == ReferenceCatalog.MissionTypes.Single(m => m.Code == spec.Mission).Robot).SlotKg;
            Require(spec.Capacity * spec.Kg <= slotKg, $"Item {spec.Code} exceeds the slot load.");
        }

        foreach (var (code, name, description) in ReferenceCatalog.Floors)
        {
            var zone = await EnsureAsync(new Zone { Id = Guid.NewGuid(), Code = code, Name = name, IsActive = true,
                OperationMode = ZoneMode.Normal, Description = description }, x => x.Code, code);
            Compare(zone.Name, name, code, "Name");
            Compare(zone.Description, description, code, "Description");
            await SeedFloorAsync(zone, robotTypes);
        }

        foreach (var (missionCode, floor, locationCode) in ReferenceCatalog.Pickups)
        {
            var zone = await db.Zones.SingleAsync(x => x.Code == floor);
            var location = await db.Locations.SingleAsync(x => x.ZoneId == zone.Id && x.Code == locationCode);
            var missionId = missions[missionCode].Id;
            var existing = await db.MissionTypePickupLocations.SingleOrDefaultAsync(x => x.MissionTypeId == missionId && x.ZoneId == zone.Id);
            Count(nameof(MissionTypePickupLocation), existing is null);
            if (existing is null)
                db.MissionTypePickupLocations.Add(new MissionTypePickupLocation { Id = Guid.NewGuid(), MissionTypeId = missionId, ZoneId = zone.Id, LocationId = location.Id });
            else Compare(existing.LocationId, location.Id, $"{missionCode}/{floor}", "pickup location");
        }

        foreach (var (key, value) in ReferenceCatalog.Settings)
        {
            var setting = await EnsureAsync(new SystemSetting { Key = key, Value = value, Description = ReferenceCatalog.Marker,
                UpdatedAt = DateTime.UtcNow }, x => x.Key, key);
            Compare(setting.Value, value, key, "Value");
        }

        await db.SaveChangesAsync();
        await AccountSeeder.RunAsync(db, defaultPassword, Count, Warn);
        foreach (var (table, count) in counts)
            Console.WriteLine($"{table}: added={count.Added}, skipped={count.Skipped}");
        Console.WriteLine($"TOTAL: added={counts.Values.Sum(x => x.Added)}, skipped={counts.Values.Sum(x => x.Skipped)}, null columns filled={filled}");
    }

    private async Task SeedFloorAsync(Zone zone, IReadOnlyDictionary<string, RobotType> robotTypes)
    {
        var mapReplaced = await MapSeeder.EnsurePublishedAsync(db, zone);
        Count(nameof(MapVersion), mapReplaced);
        var map = await db.MapVersions.SingleAsync(x => x.ZoneId == zone.Id && x.Status == MapVersionStatus.Published);
        var nodeCodes = await db.MapNodes.Where(x => x.MapVersionId == map.Id).Select(x => x.Code).ToListAsync();

        foreach (var spec in ReferenceCatalog.Locations(zone.Code))
        {
            Require(nodeCodes.Contains(spec.Code), $"{zone.Code} map has no node {spec.Code}.");
            var location = await EnsureAsync(new Location { Id = Guid.NewGuid(), ZoneId = zone.Id, Code = spec.Code, Name = spec.Name,
                MapNodeCode = spec.Code, Kind = spec.Kind, IsActive = true, Description = ReferenceCatalog.Marker, RectX = spec.RectX,
                RectY = spec.RectY, RectW = spec.RectW, RectH = spec.RectH,
                SortOrder = Array.IndexOf(ReferenceCatalog.Locations(zone.Code), spec) + 1 }, x => x.Code, spec.Code);
            Require(location.ZoneId == zone.Id && location.Kind == spec.Kind && location.MapNodeCode == spec.Code,
                $"Location {spec.Code} has incompatible floor/kind/node. Run migration 022 first.");
            if (mapReplaced && ReferenceCatalog.OlderMarkers.Contains(location.Description))
            {
                // The seeded map moved: rooms made by an earlier seed follow it. Rows edited by people keep their values.
                (location.RectX, location.RectY, location.RectW, location.RectH) = (spec.RectX, spec.RectY, spec.RectW, spec.RectH);
                location.Description = ReferenceCatalog.Marker;
            }
            location.RectX = Fill(location.RectX, spec.RectX, spec.Code, "RectX");
            location.RectY = Fill(location.RectY, spec.RectY, spec.Code, "RectY");
            location.RectW = Fill(location.RectW, spec.RectW, spec.Code, "RectW");
            location.RectH = Fill(location.RectH, spec.RectH, spec.Code, "RectH");
            Compare(location.Name, spec.Name, spec.Code, "Name");
            Compare(location.IsActive, true, spec.Code, "IsActive");
            if (!spec.IsStation) continue;
            var stationType = spec.Kind == LocationKind.CleanStation ? "CLEAN" : "STANDARD";
            var station = await EnsureAsync(new ChargingStation { Id = Guid.NewGuid(), LocationId = location.Id, Name = $"{zone.Code} – {spec.Name}",
                StationType = stationType, Capacity = spec.Ports, Status = StationStatus.Operational }, x => x.LocationId, location.Id);
            Compare(station.Capacity, spec.Ports, spec.Code, "Capacity");
            Compare(station.StationType, stationType, spec.Code, "StationType");
        }
        var known = ReferenceCatalog.Locations(zone.Code).Select(x => x.Code).ToHashSet();
        foreach (var code in await db.Locations.Where(x => x.ZoneId == zone.Id && x.IsActive).Select(x => x.MapNodeCode).ToListAsync())
            if (!known.Contains(code)) Warn($"{zone.Code}: active location on node {code} is not in the frontend map; left unchanged.");
        await db.SaveChangesAsync();

        foreach (var spec in ReferenceCatalog.Robots.Where(x => x.Floor == zone.Code))
        {
            var home = ReferenceCatalog.Locations(zone.Code).Single(x => x.Code == spec.Home);
            var station = await db.ChargingStations.SingleAsync(x => x.Location.ZoneId == zone.Id && x.Location.Code == spec.Home);
            var (x, y) = HomePosition(spec.Code, spec.Home, home);
            // Like POST /robots: INACTIVE until the first MQTT connection.
            var robot = await EnsureAsync(new Robot { Id = Guid.NewGuid(), RobotCode = spec.Code, RobotTypeId = robotTypes[spec.Type].Id,
                ZoneId = zone.Id, HomeChargingStationId = station.Id, State = RobotState.Inactive, AwaitingFirstConnection = true,
                Battery = spec.Battery, CurrentX = x, CurrentY = y, CreatedAt = DateTime.UtcNow }, r => r.RobotCode, spec.Code);
            Require(robot.RobotTypeId == robotTypes[spec.Type].Id && robot.ZoneId == zone.Id, $"Robot {spec.Code} has another type or floor.");
            robot.HomeChargingStationId = Fill(robot.HomeChargingStationId, station.Id, spec.Code, "HomeChargingStationId");
            robot.CurrentX ??= x;
            robot.CurrentY ??= y;
            for (var slot = 1; slot <= robotTypes[spec.Type].Slots; slot++)
            {
                var exists = await db.RobotCompartments.AnyAsync(c => c.RobotId == robot.Id && c.SlotNo == slot);
                Count(nameof(RobotCompartment), !exists);
                if (!exists) db.RobotCompartments.Add(new RobotCompartment { RobotId = robot.Id, SlotNo = slot, State = CompartmentState.Empty });
            }
        }
        await db.SaveChangesAsync();
    }

    // Same spacing as placeHome() in engine.js: 26 px between robots sharing a station.
    internal static (double X, double Y) HomePosition(string robot, string homeCode, ReferenceCatalog.LocationSpec home)
    {
        var group = ReferenceCatalog.Robots.Where(x => x.Home == homeCode).Select(x => x.Code).ToList();
        return (Math.Round(home.X + (group.IndexOf(robot) - (group.Count - 1) / 2.0) * 2.6, 2), home.Y);
    }

    private async Task<T> EnsureAsync<T, TKey>(T candidate, Expression<Func<T, TKey>> keySelector, TKey key) where T : class
    {
        var predicate = Expression.Lambda<Func<T, bool>>(
            Expression.Equal(keySelector.Body, Expression.Constant(key, typeof(TKey))), keySelector.Parameters);
        var existing = await db.Set<T>().SingleOrDefaultAsync(predicate);
        Count(typeof(T).Name, existing is null);
        if (existing is not null) return existing;
        db.Set<T>().Add(candidate);
        await db.SaveChangesAsync();
        return candidate;
    }

    private T? Fill<T>(T? current, T? wanted, string code, string column)
    {
        if (current is null && wanted is not null) { filled++; return wanted; }
        Compare(current, wanted, code, column);
        return current;
    }

    private static void Compare<T>(T current, T wanted, string code, string column)
    {
        if (!EqualityComparer<T>.Default.Equals(current, wanted))
            Warn($"{code}.{column} differs from the frontend catalogue; left unchanged.");
    }

    private static void Warn(string message) => Console.WriteLine($"WARNING: {message}");

    private void Count(string type, bool added)
    {
        var count = counts.GetValueOrDefault(type);
        counts[type] = (count.Added + (added ? 1 : 0), count.Skipped + (added ? 0 : 1));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message + " Existing data was not overwritten; transaction rolled back.");
    }
}
