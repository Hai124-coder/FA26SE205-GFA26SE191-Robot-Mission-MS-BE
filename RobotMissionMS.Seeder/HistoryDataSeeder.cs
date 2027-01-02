using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Seeder;

/// <summary>
/// The past two weeks of the hospital, so that the reports, lists and charts have something to show. All of it is over since yesterday
/// evening: no robot row changes, no command is written, nothing is left waiting. The plans are made by the planner of the system on the
/// published map; rows and sentences are the ones the services write. The same day always gets the same content, only the dates move.
/// This file: people, items, timetable, rounds. HistoryDeliveries.cs: files, plans, trips. HistoryIncidents.cs: what goes wrong.
/// </summary>
public sealed partial class HistoryDataSeeder(RobotMissionDbContext db, DateTime? clock = null)
{
    internal const int Days = 14;
    private const string FirstPlan = "L-006";
    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);
    private readonly DateTime today = VietnamTime.StartOfDay(clock ?? DateTime.UtcNow);

    // Free numbers under the sequences of the database (NV and YC start at 1000, the others at 100).
    private readonly Dictionary<string, int> codes = new() { ["NV"] = 111, ["YC"] = 48, ["L"] = 6, ["NH"] = 3, ["SC"] = 3, ["FILE"] = 4 };
    private readonly Dictionary<string, Floor> floors = [];
    private readonly Dictionary<Guid, Machine> machines = [];
    private readonly Dictionary<DateTime, int> moments = [];
    private readonly List<(HospitalFile File, Batch Batch)> imported = [];
    private Dictionary<string, Zone> zones = [];
    private Dictionary<string, Location> places = [];
    private Dictionary<string, MissionType> types = [];
    private Dictionary<string, Item> items = [];
    private Dictionary<string, User> people = [];
    private QueuePrioritySettings queue;

    private sealed record Floor(Zone Zone, PlanningContext Planning);

    /// <summary>A robot, the time it is free again and its battery.</summary>
    private sealed class Machine(Robot robot, PlannerRobot planned)
    {
        public Robot Robot { get; } = robot;
        public PlannerRobot Planned { get; } = planned;
        public DateTime Free { get; set; }
        public double Battery { get; set; } = 100;
    }

    /// <summary>False when the history is already there. The caller owns the transaction.</summary>
    public async Task<bool> RunAsync(CancellationToken ct = default)
    {
        if (await db.DispatchPlans.AnyAsync(plan => plan.PlanCode == FirstPlan, ct))
        {
            Console.WriteLine($"History already present (plan {FirstPlan}). Nothing added.");
            return false;
        }
        await LoadAsync(ct);
        AddPeople();
        AddItems();
        AddForgottenPasswords();
        var timetable = AddTimetable();
        await db.SaveChangesAsync(ct);

        for (var day = 0; day < Days; day++)
        {
            var weekday = VietnamTime.Local(At(day, "12:00")).DayOfWeek;
            var weekend = weekday is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var work = new List<(DateTime At, Func<Task> Run)>();
            foreach (var (schedule, route) in timetable.Where(value => value.Schedule.DaysOfWeek.Contains(weekday == DayOfWeek.Sunday ? 7 : (int)weekday)))
            {
                var (number, slot) = (day, At(day, schedule.RunTime.ToString("HH:mm")));
                work.Add((slot, () => RoundAsync(number, schedule, route, slot, ct)));
            }
            var stories = HistoryCatalog.Stories.Where(story => story.Day == day).ToDictionary(story => story.Slot);
            foreach (var wave in HistoryCatalog.Waves)
            {
                // 'c' and 'd' are the hand-made versions of C and D: not on a day whose story needs the file.
                var story = stories.GetValueOrDefault(wave.Slot);
                if (story is null && (weekend && !wave.Weekend || !wave.OnDay(day) || stories.ContainsKey(char.ToUpperInvariant(wave.Slot)))) continue;
                var number = day;
                work.Add((At(day, wave.Time), () => WaveAsync(number, wave, story, weekend, ct)));
            }
            foreach (var (_, run) in work.OrderBy(value => value.At)) await run();
            await db.SaveChangesAsync(ct);

            // A lot points to its file and the file to its lot: the second link needs both rows.
            foreach (var (file, batch) in imported) (file.ImportedBatchId, file.ImportedAt, file.ImportedByUserId) = (batch.Id, batch.CommittedAt, batch.CommittedByUserId);
            imported.Clear();
            await db.SaveChangesAsync(ct);
        }
        Console.WriteLine($"History added: {Days} days, missions={codes["NV"] - 111}, plans={codes["L"] - 6}, incidents={codes["SC"] - 3}, files={codes["FILE"] - 4}, "
            + $"users={HistoryCatalog.Staff.Length}, items={HistoryCatalog.Items.Length}.");
        return true;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Require(await db.DispatchPlans.AnyAsync(plan => plan.PlanCode == "L-001", ct), "The history continues the demo data. Run --demo first.");
        zones = await db.Zones.ToDictionaryAsync(zone => zone.Code, ct);
        places = await db.Locations.ToDictionaryAsync(location => location.Code, ct);
        types = await db.MissionTypes.ToDictionaryAsync(type => type.Code, ct);
        items = await db.Items.ToDictionaryAsync(item => item.Code, ct);
        people = await db.Users.Where(user => user.DeletedAt == null).ToDictionaryAsync(user => user.Username, ct);
        queue = await QueuePriority.LoadAsync(db, ct);
        var robots = await db.Robots.Include(robot => robot.RobotType).Where(robot => robot.DecommissionedAt == null).ToDictionaryAsync(robot => robot.Id, ct);
        foreach (var spec in ReferenceCatalog.Floors)
        {
            var planning = zones.TryGetValue(spec.Code, out var zone) ? await PlanningContext.LoadAsync(db, zone, today, ct) : null;
            Require(planning is { Map: not null }, "Reference data is incomplete. Run --apply first.");
            floors[spec.Code] = new Floor(zone!, planning!);
            foreach (var planned in planning!.Robots) machines[planned.Id] = new Machine(robots[planned.Id], planned);
        }
        Require(ReferenceCatalog.Items.All(item => items.ContainsKey(item.Code)) && ReferenceCatalog.Robots.All(robot => machines.Values.Any(value => value.Robot.RobotCode == robot.Code)),
            "Reference data is incomplete. Run --apply first.");
    }

    // ---------- People, items, forgotten passwords ----------

    private void AddPeople()
    {
        var roles = db.Roles.ToDictionary(role => role.Name);
        var hasher = new PasswordHasher<User>();
        var founder = people.Values.OrderByDescending(user => user.IsFixed).ThenBy(user => user.CreatedAt).First(user => user.RoleId == roles["ADMIN"].Id);
        foreach (var (person, index) in HistoryCatalog.Staff.OrderByDescending(person => person.Username == HistoryCatalog.Admin).Select((person, index) => (person, index)))
        {
            Require(!people.ContainsKey(person.Username), $"The account {person.Username} already exists.");
            var created = person.Username == HistoryCatalog.Newcomer ? At(Days - 6, "09:05") : At(Days - 70 + (index > 0 ? 1 : 0), "08:20").AddMinutes(6 * index);
            var user = new User { Id = Guid.NewGuid(), Username = person.Username, FullName = person.FullName, RoleId = roles[person.Role].Id,
                ZoneId = person.Floor is null ? null : zones[person.Floor].Id, IsActive = person.Active, CreatedAt = created, LastLoginAt = LastLogin(person) };
            // Nobody knows this password: an Admin resets it before the account is used.
            user.PasswordHash = hasher.HashPassword(user, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            db.Add(user);
            people[user.Username] = user;
            Log(created, "USER_CREATED", $"User:{user.Id:D}", null, index == 0 ? founder : people[HistoryCatalog.Admin]);
        }
    }

    private DateTime? LastLogin(HistoryCatalog.Person person)
    {
        if (person.Username == HistoryCatalog.Newcomer) return null;
        if (!person.Active) return At(Days - HistoryCatalog.ForgottenPasswords.Last(value => value.Username == person.Username).DaysAgo - 9, "08:16");
        if (person.Shift == 0) return At(Days - 1, person.Username == HistoryCatalog.Admin ? "08:31" : "08:07");
        // The last shift: the two people of a shift take turns.
        var first = HistoryCatalog.Staff.First(other => other.Floor == person.Floor && other.Shift == person.Shift) == person;
        return At(Days - (first == ((Days - 1) % 2 == 0) ? 1 : 2), person.Shift == 1 ? "05:56" : "13:57");
    }

    private void AddItems()
    {
        for (var i = 0; i < HistoryCatalog.Items.Length; i++)
        {
            var spec = HistoryCatalog.Items[i];
            Require(!items.ContainsKey(spec.Code), $"The item {spec.Code} already exists.");
            var item = new Item { Id = Guid.NewGuid(), Code = spec.Code, Name = spec.Name, MissionTypeId = types[spec.Mission].Id, Unit = spec.Unit, MaxQtyPerSlot = spec.Capacity,
                IsActive = true, Description = ReferenceCatalog.Marker, Packaging = spec.Packaging, KgPerUnit = spec.Kg, CapacityLimitReason = spec.LimitReason,
                CapacityLimitNote = spec.LimitNote, SortOrder = ReferenceCatalog.Items.Length + i + 1 };
            db.Add(item);
            items[item.Code] = item;
            Log(At(Days - 66, "10:10").AddMinutes(4 * i), "ITEM_CREATED", $"Item:{item.Code}", null, people[HistoryCatalog.Admin], text: $"{item.Code} · {item.Name} · {spec.Mission}");
        }
    }

    private void AddForgottenPasswords()
    {
        var admin = people[HistoryCatalog.Admin];
        for (var i = 0; i < HistoryCatalog.ForgottenPasswords.Length; i++)
        {
            var (username, daysAgo, clockTime, result, minutes, note) = HistoryCatalog.ForgottenPasswords[i];
            var user = people[username];
            var asked = At(Days - daysAgo, clockTime).AddSeconds(7 * i % 60);
            var done = asked.AddMinutes(minutes).AddSeconds(11 * i % 60);
            var request = new PasswordResetRequest { Id = Guid.NewGuid(), RequestCode = $"YM-{i + 1}", UserId = user.Id, Note = note, Status = result, RequestedAt = asked, ProcessedAt = done,
                ProcessedByUserId = result == PasswordResetRequestStatus.Cancelled ? null : admin.Id };
            db.Add(request);
            Log(asked, "PASSWORD_RESET_REQUESTED", $"User:{user.Id:D}", null);
            if (result == PasswordResetRequestStatus.Cancelled) Log(done, "PASSWORD_RESET_REQUEST_CANCELLED", $"User:{user.Id:D}", null);
            else if (result == PasswordResetRequestStatus.Done)
            {
                Log(done, "USER_PASSWORD_RESET", $"User:{user.Id:D}", null, admin);
                Log(done.AddSeconds(95 + 13 * i % 120), "PASSWORD_CHANGED", $"User:{user.Id:D}", null, user);
            }
            else
            {
                Log(done, "PASSWORD_RESET_REQUEST_REJECTED", $"PasswordResetRequest:{request.Id:D}", null, admin);
                Log(done.AddSeconds(50), "USER_STATUS_CHANGED", $"User:{user.Id:D}", null, admin);
            }
        }
    }

    // ---------- The old timetable and its rounds ----------

    private List<(MissionSchedule Schedule, List<Location> Route)> AddTimetable()
    {
        var result = new List<(MissionSchedule, List<Location>)>();
        foreach (var (code, typeCode, floor, time, days) in HistoryCatalog.Timetable)
        {
            var type = types[typeCode];
            var waste = typeCode == "WASTE_COLLECTION";
            var route = ReferenceCatalog.Locations(floor).Where(place => place.Kind == (waste ? LocationKind.WastePoint : LocationKind.Corridor)).OrderBy(place => place.PxX)
                .Select(place => places[place.Code]).ToList();
            if (waste) route.Add(places[floor + "-WASTE"]);
            var created = At(Days - 61, "09:00").AddMinutes(3 * result.Count);
            var deleted = At(Days - 1, "21:58").AddSeconds(9 * result.Count);
            var by = OnDuty(floor, created).Main;
            var schedule = new MissionSchedule { Id = Guid.NewGuid(), ScheduleCode = code, Name = $"{type.Name} {floor} {time}", MissionTypeId = type.Id, MissionType = type, ZoneId = zones[floor].Id,
                Zone = zones[floor], DaysOfWeek = [.. days], RunTime = TimeOnly.Parse(time), IsActive = false, CreatedByUserId = by.Id, CreatedAt = created, DeletedAt = deleted };
            db.Add(schedule);
            for (var i = 0; i < route.Count; i++) db.Add(new MissionScheduleStop { Id = Guid.NewGuid(), ScheduleId = schedule.Id, Seq = i + 1, LocationId = route[i].Id });
            Log(created, "SCHEDULE_CREATED", $"Schedule:{schedule.Id:D}", schedule.ZoneId, by, text: $"Tạo lịch {code} · {type.Name} {floor} · {time}");
            Log(deleted, "SCHEDULE_DELETED", $"Schedule:{schedule.Id:D}", schedule.ZoneId, OnDuty(floor, deleted).Main, text: $"Xoá lịch {code}");
            result.Add((schedule, route));
        }
        return result;
    }

    /// <summary>One automatic run: the robot of the floor passes every point of the route.</summary>
    private async Task RoundAsync(int day, MissionSchedule schedule, List<Location> route, DateTime slot, CancellationToken ct)
    {
        var (type, zone) = (schedule.MissionType, schedule.Zone);
        var random = new Random(day * 1000 + schedule.RunTime.Hour * 10 + zone.Code[^1]);
        var waste = type.Code == "WASTE_COLLECTION";
        var machine = machines.Values.Single(value => value.Robot.ZoneId == zone.Id && value.Robot.RobotTypeId == type.RobotTypeId);
        var at = slot.AddSeconds(random.Next(2, 20));
        var run = new MissionScheduleRun { Id = Guid.NewGuid(), ScheduleId = schedule.Id, ScheduledFor = slot, CreatedAt = at, Status = ScheduleRunStatus.MissionCreated,
            RouteSnapshot = JsonSerializer.Serialize(new { missionTypeCode = type.Code, floor = zone.Code, stops = route.Select((place, i) => new { Seq = i + 1, code = place.Code }) }) };
        if (waste && HistoryCatalog.LateRounds.Contains((day, zone.Code))) at = LateRound(run, schedule, machine, slot, random);
        db.Add(run);

        var mission = new Mission { Id = Guid.NewGuid(), MissionCode = Code("NV"), MissionTypeId = type.Id, MissionType = type, ZoneId = zone.Id, ScheduleId = schedule.Id, ScheduledFor = slot,
            Priority = MissionPriority.Normal, Status = MissionStatus.Pending, Note = $"Từ lịch {schedule.ScheduleCode}", CreatedAt = at };
        db.Add(mission);
        (run.MissionId, run.LastEvaluatedAt, run.CompletedAt) = (mission.Id, at, at);
        var trip = AddTrip((await TripCodesAsync(1, ct))[0], waste ? TripKind.Waste : TripKind.Clean, machine, at, [mission], route.Select(place => (place, TripStopAction.RoutePoint)));
        Move(mission, MissionStatus.Assigned, at, null, "Scheduled route trip created.");
        Log(at, "SCHEDULE_RUN_MISSION_CREATED", $"ScheduleRun:{run.Id:D}", null);

        var ride = new Ride(machine, floors[zone.Code].Planning, random, at.AddSeconds(2));
        Apply(trip, TripExecutionEventType.Started, ride.At);
        foreach (var stop in trip.TripStops.OrderBy(stop => stop.Seq).ToList())
        {
            ride.To(stop.Location);
            Apply(trip, TripExecutionEventType.Arrived, ride.At, stop);
            ride.At = ride.At.AddSeconds(waste ? random.Next(20, 46) : random.Next(5, 11));
            Apply(trip, TripExecutionEventType.StopCompleted, ride.At, stop);
        }
        GoHome(trip, machine, ride);
    }

    // ---------- Shared ----------

    /// <summary>A robot on its way: where it is, the time, and the metres so far.</summary>
    private sealed class Ride(Machine machine, PlanningContext planning, Random random, DateTime start)
    {
        private string place = machine.Planned.Home ?? throw new InvalidOperationException($"{machine.Robot.RobotCode} has no home station. Run --apply first.");
        public DateTime At { get; set; } = start;
        public double Metres { get; private set; }

        public double To(Location location) => To(location.MapNodeCode);
        public double Home() => To(machine.Planned.Home!);

        /// <summary>Seconds of the way: the speed of the robot type, a little slower or faster than planned.</summary>
        private double To(string node)
        {
            var metres = planning.Routes.Distance(place, node);
            var seconds = Math.Round(metres / machine.Planned.SpeedMs * (0.97 + random.NextDouble() * 0.15));
            (place, Metres, At) = (node, Metres + metres, At.AddSeconds(seconds));
            return seconds;
        }
    }

    /// <summary>The last way of a trip. Under 95 % the robot charges by itself (contract mqtt.md, section 4) and is free when that is over.</summary>
    private void GoHome(Trip trip, Machine machine, Ride ride)
    {
        ride.Home();
        machine.Battery -= ride.Metres * floors[trip.Zone.Code].Planning.Settings.Battery.PercentPerMeter;
        machine.Free = ride.At;
        var percent = (int)Math.Round(machine.Battery);
        var charges = percent < 95;
        Apply(trip, TripExecutionEventType.Completed, ride.At, reported: charges ? "CHARGING" : "IDLE");
        if (!charges) return;

        var session = new ChargingSession { Id = Guid.NewGuid(), RobotId = machine.Robot.Id, ChargingStationId = machine.Robot.HomeChargingStationId!.Value, Status = ChargingSessionStatus.Completed,
            QueuedAt = ride.At, StartedAt = ride.At, EndedAt = ride.At.AddSeconds(95 - percent), BatteryAtStart = percent, BatteryAtEnd = 95 };
        db.Add(session);
        Log(ride.At, "CHARGING_SESSION_STARTED", $"ChargingSession:{session.Id:D}", trip.ZoneId, kind: "info", text: $"{machine.Robot.RobotCode} về trạm, tự sạc pin ({percent}%)");
        Log(session.EndedAt.Value, "CHARGING_SESSION_COMPLETED", $"ChargingSession:{session.Id:D}", null);
        (machine.Battery, machine.Free) = (95, session.EndedAt.Value);
    }

    private Trip AddTrip(string code, TripKind kind, Machine machine, DateTime at, IReadOnlyList<Mission> missions, IEnumerable<(Location Place, TripStopAction Action)> stops,
        DispatchPlan? plan = null, User? by = null, Trip? replaces = null)
    {
        var zone = zones.Values.Single(value => value.Id == machine.Robot.ZoneId);
        var trip = new Trip { Id = Guid.NewGuid(), TripCode = code, ZoneId = zone.Id, Zone = zone, RobotId = machine.Robot.Id, Robot = machine.Robot, MapVersionId = floors[zone.Code].Planning.Map!.Id,
            Kind = kind, PlanId = plan?.Id, ReplacesTripId = replaces?.Id, DispatchedByUserId = by?.Id, Status = TripStatus.Dispatched, CreatedAt = at, DispatchedAt = at };
        db.Add(trip);
        foreach (var (place, action) in stops) AddStop(trip, place, action);
        foreach (var mission in missions)
        {
            mission.Trip?.Missions.Remove(mission);
            (mission.TripId, mission.Trip) = (trip.Id, trip);
            if (!trip.Missions.Contains(mission)) trip.Missions.Add(mission);
        }
        return trip;
    }

    private TripStop AddStop(Trip trip, Location place, TripStopAction action)
    {
        var stop = new TripStop { Id = Guid.NewGuid(), TripId = trip.Id, Seq = trip.TripStops.Count + 1, LocationId = place.Id, Location = place, Action = action, Status = TripStopStatus.Pending };
        if (!trip.TripStops.Contains(stop)) trip.TripStops.Add(stop);
        db.Add(stop);
        return stop;
    }

    /// <summary>A message of the robot, stored as TripExecutionService stores it: the rows, the plain log, then the lines of the feed.</summary>
    private void Apply(Trip trip, TripExecutionEventType type, DateTime at, TripStop? stop = null, Mission? mission = null, string? reported = null)
    {
        var onboard = trip.Missions.Where(value => value.OnboardSince is not null).OrderBy(value => value.SlotNo).ToList();
        var missions = trip.Missions.OrderBy(value => value.SlotNo).ToList();
        var round = trip.Kind is TripKind.Waste or TripKind.Clean;
        string? action = null;
        switch (type)
        {
            case TripExecutionEventType.Started:
                (trip.Status, trip.StartedAt, action) = (TripStatus.InProgress, at, "TRIP_STARTED");
                foreach (var value in round ? missions : []) { value.StartedAt = at; Move(value, MissionStatus.InProgress, at, null, "ROBOT_ROUTE_STARTED"); }
                break;
            case TripExecutionEventType.Arrived:
                (stop!.Status, stop.ArrivedAt) = (TripStopStatus.Arrived, at);
                break;
            case TripExecutionEventType.PickupCompleted:
                foreach (var value in missions)
                {
                    value.PickedUpAt = value.StartedAt = value.OnboardSince = at;
                    Move(value, MissionStatus.InProgress, at, null, "ROBOT_PICKUP_COMPLETED");
                }
                break;
            case TripExecutionEventType.CompartmentEmpty:
                (mission!.CompletedAt, mission.OnboardSince, action) = (at, null, "MISSION_COMPLETED");
                Move(mission, MissionStatus.Completed, at, null, "ROBOT_COMPARTMENT_EMPTY");
                break;
            case TripExecutionEventType.DeliveryFailed:
                (mission!.FailReason, mission.FailNote) = (MissionFailReason.NoRecipient, TripEvents.NoRecipient(trip, mission, at));
                mission.FailCount++;
                Move(mission, MissionStatus.DeliveryFailed, at, null, "ROBOT_DELIVERY_FAILED");
                break;
            case TripExecutionEventType.StopCompleted:
                (stop!.Status, stop.DepartedAt, action) = (TripStopStatus.Done, at, "TRIP_STOP_COMPLETED");
                if (stop.Action == TripStopAction.Return) foreach (var value in onboard) (value.OnboardSince, value.ReturnedAt) = (null, at);
                else if (onboard.Count > 0 && trip.TripStops.All(value => value.Status == TripStopStatus.Done))
                {
                    // Cargo is left after the last department: it goes back to where it came from.
                    var store = trip.TripStops.First(value => value.Action == TripStopAction.Pickup).Location;
                    AddStop(trip, store, TripStopAction.Return);
                    Log(at, "TRIP_RETURN_ADDED", $"Trip:{trip.Id:D}", trip.ZoneId, kind: "info", text: $"{trip.Robot.RobotCode} mang {onboard.Count} ngăn chưa giao được về {store.Name}");
                }
                break;
            case TripExecutionEventType.Completed:
                (trip.Status, trip.CompletedAt, action) = (TripStatus.Completed, at, "TRIP_COMPLETED");
                foreach (var value in round ? missions : []) { value.CompletedAt = at; Move(value, MissionStatus.Completed, at, null, "ROBOT_ROUTE_COMPLETED"); }
                break;
        }
        if (action is not null) Log(at, action, mission is null ? $"Trip:{trip.Id:D}" : $"Mission:{mission.Id:D}", trip.ZoneId);
        var message = new TripExecutionEvent(trip.Id, trip.RobotId, type, new DateTimeOffset(at, TimeSpan.Zero), stop?.Seq, mission?.Id, reported);
        foreach (var line in TripEvents.Describe(message, trip, at, false, onboard, Punctuality.DefaultSeconds).ToList()) Add(line);
    }

    private void Move(Mission mission, MissionStatus to, DateTime at, User? by, string reason)
    {
        db.Add(new MissionStatusHistory { Id = Guid.NewGuid(), MissionId = mission.Id, FromStatus = mission.Status, ToStatus = to, ChangedAt = at, ChangedByUserId = by?.Id, Reason = reason });
        (mission.Status, mission.Version) = (to, mission.Version + 1);
    }

    private void Log(DateTime at, string action, string target, Guid? zone, User? by = null, string? kind = null, string? text = null) =>
        Add(new ActivityLog { UserId = by?.Id, Timestamp = at, Action = action, TargetObject = target, ZoneId = zone, EventKind = kind, DisplayText = text });

    /// <summary>Lines of one moment keep their order: each is a microsecond after the one before.</summary>
    private void Add(ActivityLog line)
    {
        var order = moments[line.Timestamp] = moments.GetValueOrDefault(line.Timestamp, -1) + 1;
        line.Timestamp = line.Timestamp.AddMicroseconds(order);
        db.Add(line);
    }

    /// <summary>The Operator who works at this moment, and the colleague of the same shift. They take turns by day.</summary>
    private (User Main, User Other) OnDuty(string floor, DateTime at)
    {
        var shift = VietnamTime.Local(at).Hour < 14 ? 1 : 2;
        var pair = HistoryCatalog.Staff.Where(person => person.Floor == floor && person.Shift == shift).Select(person => people[person.Username]).ToArray();
        var even = (int)Math.Floor((at - At(0, "00:00")).TotalDays) % 2 == 0;
        return even ? (pair[0], pair[1]) : (pair[1], pair[0]);
    }

    /// <summary>Day 0 is 14 days before the run, day 13 is yesterday.</summary>
    private DateTime At(int day, string time) => today.AddDays(day - Days) + TimeSpan.ParseExact(time, @"hh\:mm", null);

    private string Code(string kind)
    {
        var number = codes[kind]++;
        return $"{kind}-{number.ToString(kind is "NV" or "YC" ? "0000" : kind == "FILE" ? "0" : "000")}";
    }

    /// <summary>The numbers under 100 are free; from there on the sequence of the database goes on, or the next robot that leaves would get a code of the past.</summary>
    private async Task<string> PlanCodeAsync(CancellationToken ct)
    {
        if (codes["L"] < 100) return Code("L");
        codes["L"]++;
        return "L-" + (await db.Database.SqlQuery<long>($"SELECT nextval('public.\"PlanCode_seq\"'::regclass) AS \"Value\"").ToListAsync(ct)).Single();
    }

    /// <summary>Trip codes come from the sequence of the database, as in TripCodes.</summary>
    private async Task<List<string>> TripCodesAsync(int count, CancellationToken ct) =>
        (await db.Database.SqlQuery<long>($"SELECT nextval('public.\"TripCode_seq\"'::regclass) AS \"Value\" FROM generate_series(1, {count})").ToListAsync(ct)).Order().Select(number => $"CH-{number}").ToList();

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message + " Transaction rolled back.");
    }
}
