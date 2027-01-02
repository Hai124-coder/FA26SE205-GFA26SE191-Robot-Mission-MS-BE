using System.Text.Json;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Seeder;

// One wave: lines of a request (file or form) → missions → plan → trips, until nothing waits.
public sealed partial class HistoryDataSeeder
{
    /// <summary>A line of a request. Marked: the line the story of the wave is about.</summary>
    private sealed record Row(Location Department, Item Item, int Quantity, MissionPriority Priority, DateTime? Deadline, string Note, bool Marked = false)
    {
        public IReadOnlyList<int> Parts => RequestRowRules.Split(Quantity, Item.MaxQtyPerSlot);
    }

    private readonly HashSet<Mission> marked = [];

    private async Task WaveAsync(int day, HistoryCatalog.Wave wave, HistoryCatalog.Story? story, bool weekend, CancellationToken ct)
    {
        var random = new Random(day * 1000 + wave.Slot);
        var at = At(day, wave.Time).AddSeconds(random.Next(5, 80));
        var kind = story?.Kind ?? HistoryStory.None;
        var (medicines, supplies, specimens) = (wave.Medicines, wave.Supplies, wave.Specimens);
        if (kind == HistoryStory.TooManySupplies) (medicines, supplies) = (2, 4);
        else if (kind == HistoryStory.TightDeadline) medicines = 4;
        else if (story is null && weekend) (medicines, supplies) = (medicines - 1, supplies - 1);
        else if (story is null) (medicines, supplies, specimens) = (medicines > 0 ? medicines + random.Next(-1, 2) : 0, supplies > 1 ? supplies + random.Next(0, 2) : supplies, specimens > 0 ? specimens + random.Next(-1, 1) : 0);

        (var rows, at) = WithDeadlines(random, wave.Floor, Rows(random, wave, Math.Max(medicines, wave.Medicines > 0 ? 1 : 0), supplies, specimens, story), at, story);
        var by = OnDuty(wave.Floor, at).Main;
        var missions = wave.File ? Import(random, day, wave, rows, at, by) : EnterByHand(random, wave.Floor, rows, at, by);
        await DispatchAsync(random, wave.Floor, missions, story, ct);
    }

    // ---------- What is asked for ----------

    private List<Row> Rows(Random random, HistoryCatalog.Wave wave, int medicines, int supplies, int specimens, HistoryCatalog.Story? story)
    {
        var rows = new List<Row>();
        // Two stories need lines of equal weight, so nothing that is always urgent.
        var equal = story is { Kind: HistoryStory.TooManySupplies or HistoryStory.TightDeadline };
        foreach (var (prefix, count) in new[] { ("TH-", medicines + (story is { Kind: HistoryStory.TightDeadline } ? 1 : 0)), ("XN-", specimens), ("VT-", supplies) })
            for (var i = 0; i < count; i++)
            {
                // Different items, and different departments as long as there are any left.
                var demands = HistoryCatalog.Demands.Where(value => value.Floor == wave.Floor && value.Item.StartsWith(prefix, StringComparison.Ordinal)
                    && rows.All(row => row.Item.Code != value.Item) && !(equal && value.Priority == MissionPriority.Urgent)).ToList();
                var demand = demands[random.Next(demands.Count)];
                var served = rows.Where(row => row.Item.Code.StartsWith(prefix, StringComparison.Ordinal)).Select(row => row.Department.Code[3..]).ToHashSet();
                var free = demand.Departments.Where(code => !served.Contains(code)).ToArray();
                var department = (free.Length > 0 ? free : demand.Departments)[random.Next(free.Length > 0 ? free.Length : demand.Departments.Length)];
                // Now and then somebody in charge asks for something usual at once.
                var asked = !equal && demand.Priority != MissionPriority.Urgent && random.NextDouble() < 0.04;
                var priority = asked ? MissionPriority.Urgent : demand.Priority;
                var notes = asked ? HistoryCatalog.UrgentReasons : demand.Notes;
                var item = items[demand.Item];
                var quantity = demand.Min + demand.Step * random.Next((demand.Max - demand.Min) / demand.Step + 1);
                // A story needs one compartment per line, otherwise the first trip is full too early.
                rows.Add(new Row(places[$"{wave.Floor}-{department}"], item, story is null ? quantity : Math.Min(quantity, item.MaxQtyPerSlot), priority, null, notes[random.Next(notes.Length)]));
            }
        return rows;
    }

    /// <summary>
    /// Almost half of the lines have an appointment later on. A story of a late delivery gets the appointment that is missed: all lines
    /// of its robot, or one marked line. People write 14:10 and not 14:08, so such a wave starts a few minutes later. Up to five minutes after the
    /// appointment is still in time.
    /// </summary>
    private (List<Row> Rows, DateTime At) WithDeadlines(Random random, string floor, List<Row> rows, DateTime at, HistoryCatalog.Story? story)
    {
        var prefix = story?.Robot == "SUP" ? "VT-" : "TH-";
        var mine = rows.Where(row => row.Item.Code.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        DateTime? target = story?.Kind switch
        {
            // Enough time for the first trip, not for the line that waits for the second one.
            HistoryStory.TooManySupplies => LastDrop(floor, mine, at).AddSeconds(-150),
            HistoryStory.TightDeadline => at.AddSeconds(60),
            HistoryStory.BrokenLate => LastDrop(floor, mine, at).AddSeconds(-330),
            HistoryStory.PausedLong => at.AddSeconds(480),
            _ => null
        };
        if (target is { } missed)
        {
            var deadline = Minute(missed, 5);
            var one = story!.Kind is HistoryStory.BrokenLate or HistoryStory.PausedLong;
            return (rows.Select(row => !(one ? row == mine[0] : mine.Contains(row)) ? row
                : row with { Deadline = deadline, Priority = MissionPriority.Normal, Marked = one }).ToList(), at + (deadline - missed));
        }
        return (rows.Select(row => row.Priority == MissionPriority.Urgent || random.NextDouble() >= 0.48 ? row : row with { Deadline = Minute(at.AddMinutes(random.Next(35, 100)), 15) }).ToList(), at);
    }

    /// <summary>When the planner expects the last of these lines in its first trips.</summary>
    private DateTime LastDrop(string floor, IReadOnlyList<Row> rows, DateTime at)
    {
        var planning = floors[floor].Planning;
        var now = at.AddSeconds(45);
        var robots = planning.Robots.Select(robot => robot with { AvailableAt = now, Battery = 95 }).ToList();
        var pending = rows.Select((row, i) => new PlannerMission(Guid.NewGuid(), $"{i:00}", row.Item.MissionType.RobotTypeId, PickupOf(row).MapNodeCode, row.Department.MapNodeCode, row.Priority, null, at, 0)).ToList();
        var planner = new DispatchPlanner(planning.Settings with { Now = now }, robots, pending, planning.Routes.Distance, planning.Routes.Reachable);
        var plan = planner.Evaluate(Assign(planner, planning.Settings with { Now = now }, robots, pending), false);
        var last = plan.Trips.SelectMany(trip => trip.Missions).Max(mission => plan.Deliveries[mission.Id].Done);
        return last.AddTicks(-(last.Ticks % TimeSpan.TicksPerSecond));
    }

    private Location PickupOf(Row row) => places[ReferenceCatalog.Pickups.Single(value => value.Mission == row.Item.MissionType.Code && value.Floor == row.Department.Code[..2]).Location];

    /// <summary>A clock time: whole minutes down, or up to the next step.</summary>
    private static DateTime Minute(DateTime at, int step = 0)
    {
        var minute = at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMinute));
        return step == 0 ? minute : minute.AddMinutes((step - VietnamTime.Local(minute).Minute % step) % step);
    }

    // ---------- Files and forms ----------

    private List<Mission> Import(Random random, int day, HistoryCatalog.Wave wave, List<Row> rows, DateTime at, User by)
    {
        var zone = zones[wave.Floor];
        var local = VietnamTime.Local(At(day, wave.Time));
        var received = at.AddSeconds(-random.Next(240, 720));
        var fileCode = Code("FILE");
        var name = $"{(wave.Specimens > 0 ? "mau-xet-nghiem" : "yeu-cau")}-{wave.Floor}-{local:ddMM}-{local.Hour}h{local:mm}.xlsx";
        // A department sends one request, so its lines share the code.
        var lines = rows.GroupBy(row => row.Department).SelectMany(group => { var code = Code("YC"); return group.Select(row => (Request: code, Row: row)).ToList(); }).ToList();
        var wrong = WrongLine(int.Parse(fileCode[5..]), wave, received);
        var sheet = lines.Select(line => (line.Request, line.Row.Department.Code, line.Row.Item.Code, line.Row.Quantity, DatabaseNames.Of(line.Row.Priority), Offset(line.Row.Deadline), line.Row.Note)).ToList();
        if (wrong is { } bad) sheet.Add((bad.Request, bad.Department, bad.Item, bad.Quantity, "NORMAL", bad.Deadline is null ? null : -45, bad.Note));
        var content = DemoDataSeeder.Workbook([.. sheet], received);
        var file = new HospitalFile { Id = Guid.NewGuid(), FileCode = fileCode, FileName = name, SenderName = wave.Specimens > 0 ? "Phòng lấy mẫu" : "Khoa Dược & Kho vật tư", Content = content,
            SizeBytes = content.Length, ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", RowCount = sheet.Count, ReceivedAt = received };
        db.Add(file);
        var batch = new Batch { Id = Guid.NewGuid(), BatchCode = Code("NH"), ZoneId = zone.Id, FileName = name, HospitalFileId = file.Id, TotalRows = sheet.Count, AcceptedRows = rows.Count,
            RejectedRows = sheet.Count - rows.Count, GeneratedMissions = rows.Sum(row => row.Parts.Count), Source = BatchSource.Import, Status = BatchStatus.Committed, TemplateVersion = "RMMS-YC v4",
            CreatedByUserId = by.Id, CommittedByUserId = by.Id, CreatedAt = at.AddSeconds(-random.Next(20, 50)), UpdatedAt = at, CommittedAt = at };
        db.Add(batch);
        imported.Add((file, batch));

        var missions = new List<Mission>();
        var requests = new Dictionary<string, Request>();
        for (var i = 0; i < lines.Count; i++)
        {
            var (code, row) = lines[i];
            db.Add(new BatchRow { Id = Guid.NewGuid(), BatchId = batch.Id, RowNo = i + 5, RequestCode = code, DepartmentCode = row.Department.Code, ItemCode = row.Item.Code, QuantityText = row.Quantity.ToString(),
                PriorityText = DatabaseNames.Of(row.Priority), DeadlineText = row.Deadline is { } due ? VietnamTime.Clock(due) : null, Note = row.Note.Length > 0 ? row.Note : null, IsValid = true,
                Quantity = row.Quantity, Priority = row.Priority, ZoneId = zone.Id, DepartmentLocationId = row.Department.Id, ItemId = row.Item.Id, MissionTypeId = row.Item.MissionTypeId,
                SplitQuantities = JsonSerializer.Serialize(row.Parts), MissionsToCreate = row.Parts.Count, CreatedAt = batch.CreatedAt, UpdatedAt = batch.CreatedAt });
            if (!requests.TryGetValue(code, out var request)) requests[code] = request = AddRequest(code, batch, at, by);
            missions.AddRange(AddMissions(row, request, batch, at, by));
        }
        if (wrong is { } line)
            db.Add(new BatchRow { Id = Guid.NewGuid(), BatchId = batch.Id, RowNo = lines.Count + 5, RequestCode = line.Request, DepartmentCode = line.Department, ItemCode = line.Item, QuantityText = line.Quantity.ToString(),
                PriorityText = "NORMAL", DeadlineText = line.Deadline, Note = line.Note.Length > 0 ? line.Note : null, IsValid = false, ErrorCode = DatabaseNames.Of(line.Error), ErrorMessage = line.Message,
                ZoneId = places.GetValueOrDefault(line.Department)?.ZoneId, DepartmentLocationId = places.GetValueOrDefault(line.Department)?.Id, ItemId = items.GetValueOrDefault(line.Item)?.Id,
                MissionTypeId = items.GetValueOrDefault(line.Item)?.MissionTypeId, SplitQuantities = "[]", MissionsToCreate = 0, CreatedAt = batch.CreatedAt, UpdatedAt = batch.CreatedAt });
        Log(at, "IMPORT_COMMITTED", $"Batch:{batch.Id:D}", zone.Id, by, "info", $"Operator import {name}: {rows.Count} dòng hợp lệ → {missions.Count} nhiệm vụ");
        return missions;

        int? Offset(DateTime? deadline) => deadline is { } due ? (int)(due - Minute(received)).TotalMinutes : null;
    }

    /// <summary>Every sixth file has a line the check refuses, each time for another reason. Sentences as RequestRow.ErrorText().</summary>
    private (string Request, string Department, string Item, int Quantity, string? Deadline, string Note, RequestRowError Error, string Message)? WrongLine(int file, HistoryCatalog.Wave wave, DateTime received)
    {
        if (file % 6 != 2) return null;
        var (here, there) = wave.Floor == "F2" ? ("F2-WARD-B", "F3-OBS") : ("F3-ENT", "F2-CARD");
        var past = VietnamTime.Clock(received.AddMinutes(-45));
        return (file / 6 % 5) switch
        {
            0 => (Code("YC"), wave.Floor + "-WARD-Z", "TH-PARA", 10, null, "Gõ sai mã khoa", RequestRowError.DepartmentNotFound, $"Không có khoa “{wave.Floor}-WARD-Z” trên bản đồ (C1)"),
            1 => (Code("YC"), here, "MAY-THO", 1, null, "Máy thở (thiết bị lớn)", RequestRowError.ItemNotFound, "“MAY-THO” không có trong danh mục hàng robot chở: không tạo nhiệm vụ, kho cho người vận chuyển (C3)"),
            2 => (Code("YC"), here, "VT-GAC", 0, null, "", RequestRowError.QuantityInvalid, "Số lượng phải là số nguyên lớn hơn 0 (C1)"),
            3 => (Code("YC"), here, "TH-PARA", 10, past, "Phiếu gửi muộn", RequestRowError.DeadlinePassed, $"Giờ hẹn {past} đã qua (C1)"),
            _ => (Code("YC"), there, "TH-PARA", 20, null, "", RequestRowError.OtherFloor, $"{places[there].Name} thuộc Tầng {there[1]}: Operator tầng {there[1]} nhập dòng này")
        };
    }

    /// <summary>Forms of the page "Tạo yêu cầu", one after the other.</summary>
    private List<Mission> EnterByHand(Random random, string floor, List<Row> rows, DateTime at, User by)
    {
        var missions = new List<Mission>();
        foreach (var row in rows)
        {
            var batch = new Batch { Id = Guid.NewGuid(), BatchCode = Code("NH"), ZoneId = zones[floor].Id, TotalRows = 1, AcceptedRows = 1, GeneratedMissions = row.Parts.Count, Source = BatchSource.Manual,
                Status = BatchStatus.Committed, CreatedByUserId = by.Id, CommittedByUserId = by.Id, CreatedAt = at, UpdatedAt = at, CommittedAt = at };
            db.Add(batch);
            var request = AddRequest(Code("YC"), batch, at, by);
            missions.AddRange(AddMissions(row, request, batch, at, by));
            Log(at, "MANUAL_REQUEST_CREATED", $"Request:{request.Id:D};Code:{request.RequestCode}", zones[floor].Id, by, "info",
                $"Operator tạo {row.Parts.Count} nhiệm vụ ({request.RequestCode}): {row.Item.Name} × {row.Quantity} {row.Item.Unit} → {row.Department.Name}");
            at = at.AddSeconds(random.Next(35, 90));
        }
        return missions;
    }

    private Request AddRequest(string code, Batch batch, DateTime at, User by)
    {
        var request = new Request { Id = Guid.NewGuid(), RequestCode = code, ZoneId = batch.ZoneId!.Value, BatchId = batch.Id, Source = batch.Source, CreatedByUserId = by.Id, CreatedAt = at };
        db.Add(request);
        return request;
    }

    private List<Mission> AddMissions(Row row, Request request, Batch batch, DateTime at, User by)
    {
        var (item, pickup) = (row.Item, PickupOf(row));
        var missions = row.Parts.Select((quantity, i) => new Mission { Id = Guid.NewGuid(), MissionCode = Code("NV"), MissionTypeId = item.MissionTypeId, MissionType = item.MissionType, ZoneId = request.ZoneId,
            BatchId = batch.Id, RequestId = request.Id, RequestCode = request.RequestCode, FromLocationId = pickup.Id, FromLocation = pickup, ToLocationId = row.Department.Id, ToLocation = row.Department, ItemId = item.Id,
            Quantity = quantity, PartNo = i + 1, PartCount = row.Parts.Count, Priority = row.Priority, DeadlineAt = row.Deadline, Status = MissionStatus.Pending, CreatedByUserId = by.Id, CreatedAt = at,
            ItemCodeSnapshot = item.Code, ItemNameSnapshot = item.Name, UnitSnapshot = item.Unit, PackagingSnapshot = item.Packaging, KgPerUnitSnapshot = item.KgPerUnit,
            WeightKgSnapshot = item.KgPerUnit * quantity, Note = row.Note.Length > 0 ? row.Note : null }).ToList();
        db.AddRange(missions);
        if (row.Marked) marked.UnionWith(missions);
        return missions;
    }

    // ---------- Dispatch ----------

    /// <summary>Robots take the missions of the wave by themselves until every one of them is closed: who is free leaves, appointments wait for their time.</summary>
    private async Task DispatchAsync(Random random, string floor, List<Mission> waiting, HistoryCatalog.Story? story, CancellationToken ct)
    {
        var kind = story?.Kind ?? HistoryStory.None;
        var at = waiting.Max(mission => mission.CreatedAt).AddSeconds(floors[floor].Planning.Settings.GatherSeconds);
        if (kind == HistoryStory.PausedLong)
        {
            var (zone, by) = (floors[floor].Zone, OnDuty(floor, at).Main);
            Log(at, "DISPATCH_PAUSED", $"Zone:{zone.Id:D}", zone.Id, by, "warn", "Operator tạm dừng tự động: robot về trạm thì chờ Operator cho đi");
            at = at.AddSeconds(random.Next(690, 740));
            Log(at, "DISPATCH_RESUMED", $"Zone:{zone.Id:D}", zone.Id, by, "ok", "Operator bật lại tự động: robot sẵn sàng thì tự đi");
        }
        var failed = new List<Mission>();
        Alert? silent = null;
        var (told, first) = (false, true);
        while (waiting.Count > 0)
        {
            var by = OnDuty(floor, at).Main;
            var down = first && kind is HistoryStory.AiDown or HistoryStory.AiDownAlone && silent is null;
            var (evaluation, source, compared, chosen) = Choose(random, floor, waiting, at, down, by, edit: first && story is null);
            if (down) silent = AiDown(random, at.AddSeconds(1), kind == HistoryStory.AiDown ? by : null);
            else if (silent is { Status: not AlertStatus.Resolved }) AiBack(silent, at.AddSeconds(1));
            first = false;

            var trips = new List<Trip>();
            foreach (var planned in evaluation.Trips) trips.Add(await LeaveAsync(floor, planned, evaluation, source, compared, chosen, waiting, at, ct));
            // The story happens once: to the trip with the marked mission, or to the first one of its type of robot.
            var scene = told || story is null ? null : trips.FirstOrDefault(trip => trip.Missions.Any(marked.Contains))
                ?? (waiting.Any(marked.Contains) ? null : trips.FirstOrDefault(trip => trip.Robot.RobotCode.StartsWith(story.Robot, StringComparison.Ordinal)));
            told |= scene is not null;
            foreach (var trip in trips) failed.AddRange(await RunAsync(random, trip, trip == scene ? kind : HistoryStory.None, ct));

            waiting = waiting.Where(mission => evaluation.Waiting.Contains(mission.Id)).ToList();
            if (waiting.Count > 0) at = Next(floor, waiting, at);
            else if (failed.Count > 0)
            {
                at = new[] { at, failed.Max(mission => mission.ReturnedAt!.Value) }.Max().AddSeconds(random.Next(100, 260));
                if (kind == HistoryStory.WardAwayCancelled) foreach (var mission in failed) Cancel(mission, at, by, "Khoa báo đã lấy thuốc ở tủ trực, không cần giao nữa");
                else
                {
                    foreach (var mission in failed) Redeliver(mission, at, by);
                    waiting = failed.ToList();
                }
                failed.Clear();
                at = at.AddSeconds(2);
            }
        }
    }

    /// <summary>When something may leave again: the next robot is free, or with a free robot the next appointment comes close.</summary>
    private DateTime Next(string floor, List<Mission> waiting, DateTime at)
    {
        var early = floors[floor].Planning.Settings.EarlyMinutes;
        var times = new List<DateTime>();
        foreach (var group in waiting.GroupBy(mission => mission.MissionType.RobotTypeId))
        {
            var robots = machines.Values.Where(value => value.Robot.ZoneId == waiting[0].ZoneId && value.Robot.RobotTypeId == group.Key).ToList();
            if (robots.Count == 0) throw new InvalidOperationException($"{group.First().MissionCode}: no robot for the missions that wait.");
            if (robots.All(robot => robot.Free > at)) { times.Add(robots.Min(robot => robot.Free).AddSeconds(1)); continue; }
            // No way takes longer than five minutes, so nothing leaves before that.
            var open = group.Min(mission => mission.DeadlineAt is { } due ? due.AddMinutes(-early - 5) : at);
            times.Add(open > at ? open : at.AddSeconds(20));
        }
        return times.Min();
    }

    private (PlanEvaluation Evaluation, DispatchPlanSource Source, PlanComparedWithFirstCome Compared, Guid? Chosen) Choose(Random random, string floor, List<Mission> waiting, DateTime at, bool fallback, User by, bool edit)
    {
        var (zone, planning) = floors[floor];
        var settings = planning.Settings with { Now = at };
        var robots = machines.Values.Where(value => value.Robot.ZoneId == zone.Id)
            .Select(value => value.Planned with { AvailableAt = value.Free > at ? value.Free : at, Battery = (int)Math.Round(value.Battery) }).ToList();
        var ready = robots.Where(robot => robot.AvailableAt == at).ToList();
        // Now and then the Operator gives a mission to a robot.
        Guid? chosen = null, robotOf = null;
        if (edit && random.NextDouble() < 0.25 && waiting.Where(mission => mission.Priority != MissionPriority.Urgent && mission.DeadlineAt is null).ToList() is { Count: > 1 } calm)
        {
            var mission = calm[random.Next(calm.Count)];
            if (ready.LastOrDefault(robot => robot.TypeId == mission.MissionType.RobotTypeId) is { } robot)
            {
                (chosen, robotOf) = (mission.Id, robot.Id);
                Log(at.AddSeconds(-6), "TASK_ROBOT_CHOSEN", $"Mission:{mission.Id:D}", zone.Id, by, "info", $"Operator giao {mission.MissionCode} cho {robot.Code}");
            }
        }
        var pending = waiting.Select(mission => new PlannerMission(mission.Id, mission.MissionCode, mission.MissionType.RobotTypeId, mission.FromLocation!.MapNodeCode, mission.ToLocation!.MapNodeCode, mission.Priority,
            mission.DeadlineAt, mission.CreatedAt, QueuePriority.Score(mission, queue, at))
        {
            Earliest = mission.Priority != MissionPriority.Urgent && mission.DeadlineAt is { } due && due.AddMinutes(-settings.EarlyMinutes) is var earliest && earliest > at ? earliest : null,
            RobotId = mission.Id == chosen ? robotOf : null, Again = mission.Status == MissionStatus.Rescheduled
        }).ToList();
        var planner = new DispatchPlanner(settings, robots, pending, planning.Routes.Distance, planning.Routes.Reachable);
        var evaluation = fallback ? planner.Evaluate(planner.Fallback(ready), true) : planner.Evaluate(Assign(planner, settings, ready, pending), false);
        return (evaluation, fallback ? DispatchPlanSource.Fallback : DispatchPlanSource.Ai, planner.Compare(evaluation, ready), chosen);
    }

    /// <summary>One robot leaves: what it took is one entry of the dispatch history.</summary>
    private async Task<Trip> LeaveAsync(string floor, PlannedTrip planned, PlanEvaluation evaluation, DispatchPlanSource source, PlanComparedWithFirstCome compared, Guid? chosen, List<Mission> waiting,
        DateTime at, CancellationToken ct)
    {
        var (zone, planning) = floors[floor];
        var missions = planned.Missions.Select(value => waiting.Single(mission => mission.Id == value.Id)).ToList();
        var plan = new DispatchPlan
        {
            Id = Guid.NewGuid(), PlanCode = await PlanCodeAsync(ct), ZoneId = zone.Id, Status = DispatchPlanStatus.Released, Source = source, Reason = "Robot sẵn sàng thì tự đi", CreatedAt = at, ReleasedAt = at, Version = 1,
            ManualEditCount = missions.Count(mission => mission.Id == chosen), CandidateRobotIds = [planned.RobotId], EstimatedDistanceM = Round(planned.DistanceM),
            EstimatedDurationSec = (int)Math.Max(0, Math.Round((planned.Back - at).TotalSeconds)), LateMinutes = Round(compared.Late), BaselineLateMinutes = Round(compared.FirstComeLate),
            BaselineLateCount = compared.FirstComeLateCount, AverageDeliverySec = compared.AverageSec, BaselineAverageDeliverySec = compared.FirstComeAverageSec
        };
        db.Add(plan);
        AddPlanTrip(plan, planned, evaluation, planning, at);
        var trip = AddTrip((await TripCodesAsync(1, ct))[0], TripKind.Delivery, machines[planned.RobotId], at, missions, StopsOf(missions), plan, null);
        for (var i = 0; i < missions.Count; i++)
        {
            missions[i].SlotNo = i + 1;
            Move(missions[i], MissionStatus.Assigned, at, null, $"{trip.Robot.RobotCode} tự nhận chuyến {trip.TripCode}");
        }
        LogDispatch(trip, missions.Count, null);
        return trip;

        static decimal Round(double value) => Math.Round((decimal)value, 2);
    }

    private void AddPlanTrip(DispatchPlan plan, PlannedTrip planned, PlanEvaluation evaluation, PlanningContext planning, DateTime at)
    {
        var trip = new DispatchPlanTrip { Id = Guid.NewGuid(), PlanId = plan.Id, RobotId = planned.RobotId, MapVersionId = planning.Map!.Id, PickupLocationId = planning.LocationsByNode[planned.Pickup],
            Seq = 1, EstimatedStartAt = at, EstimatedEndAt = planned.Back, EstimatedDistanceM = Math.Round((decimal)planned.DistanceM, 2) };
        db.Add(trip);
        db.Add(new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = trip.Id, Seq = 1, LocationId = trip.PickupLocationId!.Value, Action = TripStopAction.Pickup, EstimatedArrivedAt = planned.PickupAt });
        DispatchPlanStop? stop = null;
        for (var i = 0; i < planned.Missions.Count; i++)
        {
            var mission = planned.Missions[i];
            var done = evaluation.Deliveries[mission.Id].Done;
            if (stop?.LocationId != planning.LocationsByNode[mission.Dest])
                db.Add(stop = new DispatchPlanStop { Id = Guid.NewGuid(), PlanTripId = trip.Id, Seq = (stop?.Seq ?? 1) + 1, LocationId = planning.LocationsByNode[mission.Dest], Action = TripStopAction.Drop, EstimatedArrivedAt = done });
            db.Add(new DispatchPlanTask { Id = Guid.NewGuid(), PlanId = plan.Id, MissionId = mission.Id, PlanTripId = trip.Id, DeliveryPlanStopId = stop.Id, Status = DispatchPlanTaskStatus.Assigned, SlotNo = i + 1,
                Priority = mission.Priority, EstimatedDeliveryAt = done, LateReason = evaluation.Reasons.GetValueOrDefault(mission.Id)?.Why });
        }
    }

    /// <summary>
    /// A small version of the AI scheduler: urgent missions first, each to the robot where the plan stays best, then single moves as long as
    /// one of them helps. Better: fewer urgent missions waiting, then less late, then the lower total (planner.py compares the same three).
    /// </summary>
    private static Dictionary<Guid, List<PlannerMission>> Assign(DispatchPlanner planner, PlannerSettings settings, IReadOnlyList<PlannerRobot> ready, IReadOnlyList<PlannerMission> pending)
    {
        var assign = ready.ToDictionary(robot => robot.Id, _ => new List<PlannerMission>());
        foreach (var mission in pending.OrderByDescending(mission => mission.Priority).ThenByDescending(mission => mission.RobotId is not null).ThenBy(settings.Due).ThenBy(mission => mission.Code, StringComparer.Ordinal)) Place(mission, null);
        for (var better = true; better;)
        {
            better = false;
            foreach (var mission in pending)
            {
                var from = assign.Values.FirstOrDefault(list => list.Contains(mission));
                var before = Cost(planner.Evaluate(assign, false));
                var index = from?.IndexOf(mission) ?? 0;
                from?.Remove(mission);
                if (Place(mission, before)) { better = true; continue; }
                from?.Insert(index, mission);
            }
        }
        return assign;

        // Puts the mission where it costs least; with a limit only when that is an improvement.
        bool Place(PlannerMission mission, (int, double, double)? limit)
        {
            List<PlannerMission>? best = null;
            var cost = limit;
            foreach (var robot in ready)
            {
                var list = assign[robot.Id];
                if (!DispatchPlanner.Fits(robot, list, mission) || !planner.CanReach(robot, mission) || robot.Battery < planner.BatteryNeeded(robot, [.. list, mission])) continue;
                list.Add(mission);
                var plan = planner.Evaluate(assign, false);
                var now = Cost(plan);
                list.Remove(mission);
                if (!planner.InTime(robot, plan.Trips.Single(trip => trip.RobotId == robot.Id).Missions)) continue;
                if (cost is null || now.CompareTo(cost.Value) < 0) (best, cost) = (list, now);
            }
            best?.Add(mission);
            return best is not null;
        }

        (int, double, double) Cost(PlanEvaluation plan)
        {
            return (plan.Waiting.Count(id => pending.Any(mission => mission.Id == id && mission.Priority == MissionPriority.Urgent)), Math.Round(plan.Late, 6), Math.Round(plan.Sum, 6));
        }
    }

    /// <summary>The pickup, then one stop per department.</summary>
    private static List<(Location Place, TripStopAction Action)> StopsOf(IReadOnlyList<Mission> missions)
    {
        var stops = new List<(Location, TripStopAction)> { (missions[0].FromLocation!, TripStopAction.Pickup) };
        for (var i = 0; i < missions.Count; i++)
            if (i == 0 || missions[i].ToLocationId != missions[i - 1].ToLocationId) stops.Add((missions[i].ToLocation!, TripStopAction.Drop));
        return stops;
    }

    private void LogDispatch(Trip trip, int slots, User? by) => Log(trip.DispatchedAt!.Value, "TRIP_DISPATCHED", $"Trip:{trip.Id:D}", trip.ZoneId, by, "ok",
        $"{trip.Robot.RobotCode} nhận chuyến {trip.TripCode}: lấy hàng ở {trip.TripStops.First().Location.Name}, {slots} ngăn, giao {trip.TripStops.Count - 1} khoa");

    // ---------- Trips ----------

    /// <summary>Drives a delivery trip to its end. Returns the missions whose cargo came back.</summary>
    private async Task<List<Mission>> RunAsync(Random random, Trip trip, HistoryStory story, CancellationToken ct)
    {
        var machine = machines[trip.RobotId];
        var ride = new Ride(machine, floors[trip.Zone.Code].Planning, random, trip.DispatchedAt!.Value.AddSeconds(2));
        var stops = trip.TripStops.OrderBy(stop => stop.Seq).ToList();
        Apply(trip, TripExecutionEventType.Started, ride.At);

        var pickup = stops[0];
        ride.To(pickup.Location);
        Apply(trip, TripExecutionEventType.Arrived, ride.At, pickup);
        if (story == HistoryStory.BrokenEarly && await HandOverAsync(random, trip, ride.At.AddSeconds(random.Next(9, 16)), ct)) return [];
        ride.At = story is HistoryStory.StoreSlow or HistoryStory.StoreSlowAlone ? StoreSlow(random, trip, pickup, story == HistoryStory.StoreSlow) : ride.At.AddSeconds(random.Next(25, 56));
        Apply(trip, TripExecutionEventType.PickupCompleted, ride.At, pickup);
        Apply(trip, TripExecutionEventType.StopCompleted, ride.At, pickup);

        foreach (var stop in stops.Skip(1))
        {
            var seconds = ride.To(stop.Location);
            var here = stop == stops[1] ? story : HistoryStory.None;
            var onTheWay = ride.At.AddSeconds(-Math.Round(seconds * 0.6));
            if (here is HistoryStory.Broken or HistoryStory.BrokenLate) { DeliverByHand(random, trip, onTheWay); return []; }
            if (here == HistoryStory.Obstacle) ride.At = ride.At.AddSeconds(Obstacle(trip, onTheWay));
            if (here is HistoryStory.OfflineShort or HistoryStory.OfflineLong) Offline(random, trip, onTheWay, here == HistoryStory.OfflineLong);

            Apply(trip, TripExecutionEventType.Arrived, ride.At, stop);
            ride.At = here is HistoryStory.WardSlow or HistoryStory.WardAwayAgain or HistoryStory.WardAwayCancelled ? NobodyThere(random, trip, stop, here == HistoryStory.WardSlow)
                : Unload(random, trip, stop, ride.At.AddSeconds(random.Next(15, 75)));
            Apply(trip, TripExecutionEventType.StopCompleted, ride.At, stop);
        }

        var back = trip.Missions.Where(mission => mission.OnboardSince is not null).ToList();
        if (back.Count > 0)
        {
            var store = trip.TripStops.Single(stop => stop.Action == TripStopAction.Return);
            ride.To(store.Location);
            Apply(trip, TripExecutionEventType.Arrived, ride.At, store);
            ride.At = ride.At.AddSeconds(random.Next(20, 50));
            Apply(trip, TripExecutionEventType.StopCompleted, ride.At, store);
        }
        GoHome(trip, machine, ride);
        return back;
    }

    /// <summary>The department empties its compartments one by one; then somebody presses the button, or the robot leaves by itself (A2).</summary>
    private DateTime Unload(Random random, Trip trip, TripStop stop, DateTime at)
    {
        var missions = trip.Missions.Where(mission => mission.ToLocationId == stop.LocationId && mission.OnboardSince is not null).OrderBy(mission => mission.SlotNo).ToList();
        foreach (var mission in missions)
        {
            if (mission != missions[0]) at = at.AddSeconds(random.Next(5, 16));
            Apply(trip, TripExecutionEventType.CompartmentEmpty, at, stop, mission);
            AddAttempt(mission, trip, stop, at, "SENSOR", at);
        }
        if (random.NextDouble() >= 0.3) return at.AddSeconds(random.Next(2, 7));
        var delay = missions.Max(mission => mission.MissionType.DepartDelaySec) is > 0 and var seconds ? seconds : 15;
        Log(at.AddSeconds(delay), "TRIP_DEPARTED_WITHOUT_BUTTON", $"Trip:{trip.Id:D}", trip.ZoneId, kind: "info",
            text: $"{trip.Robot.RobotCode} tại {stop.Location.Name}: ngăn đã trống nhưng không ai bấm nút, robot tự đi sau {delay} giây (A2)");
        return at.AddSeconds(delay);
    }

    /// <summary>One try to deliver, in the columns TaskCommandService fills when a mission is delivered again.</summary>
    private void AddAttempt(Mission mission, Trip trip, TripStop? stop, DateTime? confirmed, string mode, DateTime at) =>
        db.Add(new MissionDeliveryAttempt { Id = Guid.NewGuid(), MissionId = mission.Id, AttemptNo = mission.FailCount + (mode == "TIMEOUT" ? 0 : 1), TripId = trip.Id, RobotId = trip.RobotId, SlotNo = mission.SlotNo,
            ReleasedAt = trip.DispatchedAt, ArrivedAt = stop?.ArrivedAt, ConfirmedAt = confirmed, ConfirmMode = mode, TimeoutSeconds = mission.MissionType.WaitTimeoutSec,
            WaitSeconds = stop?.ArrivedAt is { } arrived && confirmed is { } end ? (int)(end - arrived).TotalSeconds : null, WeightKg = mission.WeightKgSnapshot, FailNote = mission.FailNote, ReturnedAt = mission.ReturnedAt, CreatedAt = at });

    /// <summary>TaskCommandService.RedeliverAsync: back to the queue, the failed try is kept.</summary>
    private void Redeliver(Mission mission, DateTime at, User by)
    {
        var trip = mission.Trip!;
        var stop = trip.TripStops.First(value => value.Action == TripStopAction.Drop && value.LocationId == mission.ToLocationId);
        AddAttempt(mission, trip, stop, stop.DepartedAt, "TIMEOUT", at);
        trip.Missions.Remove(mission);
        (mission.TripId, mission.Trip, mission.SlotNo, mission.FailReason, mission.FailNote, mission.PickedUpAt, mission.StartedAt, mission.ReturnedAt) = (null, null, null, null, null, null, null, null);
        Move(mission, MissionStatus.Rescheduled, at, by, "Giao lại");
        Log(at, "TASK_REDELIVERED", $"Mission:{mission.Id:D}", mission.ZoneId, by, "info",
            $"Operator đưa {mission.MissionCode} về hàng chờ để giao lại (RESCHEDULED), đi trước các đơn Thường khác");
    }

    private void Cancel(Mission mission, DateTime at, User by, string reason)
    {
        Move(mission, MissionStatus.Cancelled, at, by, reason);
        Log(at, "TASK_CANCELLED", $"Mission:{mission.Id:D}", mission.ZoneId, by);
    }
}
