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
        foreach (var (prefix, count) in new[] { ("TH-", medicines), ("XN-", specimens), ("VT-", supplies) })
            for (var i = 0; i < count; i++)
            {
                // Different items, and different departments as long as there are any left.
                var demands = HistoryCatalog.Demands.Where(value => value.Floor == wave.Floor && value.Item.StartsWith(prefix, StringComparison.Ordinal)
                    && rows.All(row => row.Item.Code != value.Item) && !(equal && value.Priority == MissionPriority.Urgent)).ToList();
                var demand = demands[random.Next(demands.Count)];
                var served = rows.Where(row => row.Item.Code.StartsWith(prefix, StringComparison.Ordinal)).Select(row => row.Department.Code[3..]).ToHashSet();
                var free = demand.Departments.Where(code => !served.Contains(code)).ToArray();
                var department = (free.Length > 0 ? free : demand.Departments)[random.Next(free.Length > 0 ? free.Length : demand.Departments.Length)];
                var other = random.NextDouble() < 0.12 && demand.Priority != MissionPriority.Urgent;
                var priority = equal ? MissionPriority.Normal : !other ? demand.Priority : demand.Priority == MissionPriority.Normal ? MissionPriority.High : MissionPriority.Normal;
                var item = items[demand.Item];
                var quantity = demand.Min + demand.Step * random.Next((demand.Max - demand.Min) / demand.Step + 1);
                // A story needs one compartment per line, otherwise the first trip is full too early.
                rows.Add(new Row(places[$"{wave.Floor}-{department}"], item, story is null ? quantity : Math.Min(quantity, item.MaxQtyPerSlot), priority, null, demand.Notes[random.Next(demand.Notes.Length)]));
            }
        return rows;
    }

    /// <summary>
    /// Almost half of the lines have a deadline, with room to spare. A story of a late delivery gets the deadline that is missed: all lines
    /// of its robot, or one marked line. People write 14:10 and not 14:08, so such a wave starts a few minutes later.
    /// </summary>
    private (List<Row> Rows, DateTime At) WithDeadlines(Random random, string floor, List<Row> rows, DateTime at, HistoryCatalog.Story? story)
    {
        var prefix = story?.Robot == "SUP" ? "VT-" : "TH-";
        var mine = rows.Where(row => row.Item.Code.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        DateTime? target = story?.Kind switch
        {
            // Enough time for the first trip, not for the line that waits for the second one.
            HistoryStory.TooManySupplies => LastDrop(floor, mine, at).AddSeconds(90),
            HistoryStory.TightDeadline => LastDrop(floor, mine, at).AddSeconds(-165),
            HistoryStory.BrokenLate => LastDrop(floor, mine, at).AddSeconds(150),
            HistoryStory.LateRelease => at.AddSeconds(750),
            _ => null
        };
        if (target is { } missed)
        {
            var deadline = Minute(missed, 5);
            var one = story!.Kind is HistoryStory.BrokenLate or HistoryStory.LateRelease;
            return (rows.Select(row => !(one ? row == mine[0] : mine.Contains(row)) ? row
                : row with { Deadline = deadline, Priority = story.Kind == HistoryStory.LateRelease ? MissionPriority.High : row.Priority, Marked = one }).ToList(), at + (deadline - missed));
        }
        return (rows.Select(row => random.NextDouble() >= 0.48 ? row : row with
        {
            Deadline = row.Priority switch
            {
                MissionPriority.Urgent => Minute(at.AddMinutes(random.Next(30, 45)), 5), MissionPriority.High => Minute(at.AddMinutes(random.Next(50, 95)), 15), _ => Minute(at.AddMinutes(random.Next(80, 175)), 30)
            }
        }).ToList(), at);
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
            RejectedRows = sheet.Count - rows.Count, GeneratedMissions = rows.Sum(row => row.Parts.Count), Source = BatchSource.Import, Status = BatchStatus.Committed, TemplateVersion = "RMMS-YC v3",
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
            3 => (Code("YC"), here, "TH-PARA", 10, past, "Phiếu gửi muộn", RequestRowError.DeadlinePassed, $"Hạn giao {past} đã qua (C1)"),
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

    // ---------- Plans ----------

    /// <summary>Plans and trips until every mission of the wave is closed.</summary>
    private async Task DispatchAsync(Random random, string floor, List<Mission> waiting, HistoryCatalog.Story? story, CancellationToken ct)
    {
        const string asked = "Lập lại theo yêu cầu Operator";
        var kind = story?.Kind ?? HistoryStory.None;
        var at = waiting.Max(mission => mission.CreatedAt).AddSeconds(kind == HistoryStory.LateRelease ? random.Next(760, 800) : random.Next(12, 50));
        var reason = asked;
        var failed = new List<Mission>();
        Alert? silent = null;
        for (var round = 1; waiting.Count > 0; round++)
        {
            var by = OnDuty(floor, at).Main;
            var down = round == 1 && kind is HistoryStory.AiDown or HistoryStory.AiDownAlone && silent is null;
            var (plan, evaluation) = Draft(random, floor, waiting, at, reason == asked ? by : null, by, reason, down, edit: round == 1 && story is null);
            if (down) silent = AiDown(random, at.AddSeconds(1), kind == HistoryStory.AiDown ? by : null);
            else if (silent is { Status: not AlertStatus.Resolved }) AiBack(silent, at.AddSeconds(1));

            var released = at.AddSeconds(random.Next(28, 75) + 40 * plan.ManualEditCount);
            var trips = await ReleaseAsync(plan, evaluation, waiting, released, by, ct);
            var scene = round > 1 || story is null ? null : trips.FirstOrDefault(trip => trip.Missions.Any(marked.Contains))
                ?? trips.FirstOrDefault(trip => trip.Robot.RobotCode.StartsWith(story.Robot, StringComparison.Ordinal));
            foreach (var trip in trips) failed.AddRange(await RunAsync(random, trip, trip == scene ? kind : HistoryStory.None, ct));

            waiting = waiting.Where(mission => evaluation.Waiting.Contains(mission.Id)).ToList();
            if (waiting.Count > 0)
            {
                // The first robot of a needed type that is free again brings the next plan.
                var next = machines.Values.Where(value => value.Free > released && waiting.Any(mission => mission.ZoneId == value.Robot.ZoneId && mission.MissionType.RobotTypeId == value.Robot.RobotTypeId))
                    .MinBy(value => value.Free) ?? throw new InvalidOperationException($"{plan.PlanCode}: no robot for the missions that wait.");
                (at, reason) = (next.Free.AddSeconds(1), $"Tự soạn vì {next.Robot.RobotCode} vừa rảnh");
            }
            else if (failed.Count > 0)
            {
                at = new[] { released, failed.Max(mission => mission.ReturnedAt!.Value) }.Max().AddSeconds(random.Next(100, 260));
                if (kind == HistoryStory.WardAwayCancelled) foreach (var mission in failed) Cancel(mission, at, by, "Khoa báo đã lấy thuốc ở tủ trực, không cần giao nữa");
                else
                {
                    foreach (var mission in failed) Redeliver(mission, at, by);
                    (waiting, reason) = (failed.ToList(), asked);
                }
                failed.Clear();
                at = at.AddSeconds(random.Next(12, 40));
            }
        }
    }

    private (DispatchPlan Plan, PlanEvaluation Evaluation) Draft(Random random, string floor, List<Mission> waiting, DateTime at, User? author, User by, string reason, bool fallback, bool edit)
    {
        var (zone, planning) = floors[floor];
        var settings = planning.Settings with { Now = at };
        var robots = machines.Values.Where(value => value.Robot.ZoneId == zone.Id)
            .Select(value => value.Planned with { AvailableAt = value.Free > at ? value.Free : at, Battery = (int)Math.Round(value.Battery) }).ToList();
        var ready = robots.Where(robot => robot.AvailableAt == at).ToList();

        // What the Operator changes by hand before the release: the priority of a mission, or its robot.
        var edits = new List<(string Action, Mission Mission)>();
        if (edit && random.NextDouble() < 0.28 && waiting.Where(mission => mission.Priority != MissionPriority.Urgent).ToList() is { Count: > 0 } calm)
        {
            var mission = calm[random.Next(calm.Count)];
            mission.Priority = mission.Priority == MissionPriority.Normal ? MissionPriority.High : MissionPriority.Urgent;
            edits.Add(("PLAN_TASK_PRIORITY_CHANGED", mission));
        }
        var pending = waiting.Select(mission => new PlannerMission(mission.Id, mission.MissionCode, mission.MissionType.RobotTypeId, mission.FromLocation!.MapNodeCode, mission.ToLocation!.MapNodeCode, mission.Priority,
            mission.DeadlineAt, mission.CreatedAt, QueuePriority.Score(mission, queue, at))).ToList();
        var planner = new DispatchPlanner(settings, robots, pending, planning.Routes.Distance, planning.Routes.Reachable);
        var assign = fallback ? planner.Fallback(ready) : Assign(planner, settings, ready, pending);
        if (edit && edits.Count == 0 && random.NextDouble() < 0.2)
            foreach (var robot in ready.Where(robot => assign[robot.Id].Count > 1))
            {
                var mission = assign[robot.Id][^1];
                if (ready.FirstOrDefault(other => other.Id != robot.Id && DispatchPlanner.Fits(other, assign[other.Id], mission)) is not { } target) continue;
                assign[robot.Id].Remove(mission); assign[target.Id].Add(mission);
                edits.Add(("PLAN_TASK_REASSIGNED", waiting.Single(value => value.Id == mission.Id)));
                break;
            }
        var evaluation = planner.Evaluate(assign, fallback);
        var baseline = planner.Evaluate(planner.Baseline(ready), true);

        var plan = new DispatchPlan { Id = Guid.NewGuid(), PlanCode = Code("L"), ZoneId = zone.Id, Status = DispatchPlanStatus.Draft, Source = fallback ? DispatchPlanSource.Fallback : DispatchPlanSource.Ai,
            Reason = reason, CreatedByUserId = author?.Id, CreatedAt = at, ManualEditCount = edits.Count, Version = 1 + edits.Count, CandidateRobotIds = ready.Select(robot => robot.Id).ToArray(),
            LateMinutes = Round(evaluation.Late), Score = Round(evaluation.Sum), EstimatedDistanceM = Round(evaluation.DistanceM), EstimatedDurationSec = Seconds(evaluation.Finish),
            BaselineLateMinutes = Round(baseline.Late), BaselineScore = Round(baseline.Sum), BaselineDistanceM = Round(baseline.DistanceM), BaselineDurationSec = Seconds(baseline.Finish), BaselineLateCount = baseline.Reasons.Count };
        db.Add(plan);
        foreach (var planned in evaluation.Trips) AddPlanTrip(plan, planned, evaluation, planning, at);
        foreach (var id in evaluation.Waiting)
            db.Add(new DispatchPlanTask { Id = Guid.NewGuid(), PlanId = plan.Id, MissionId = id, Status = DispatchPlanTaskStatus.Waiting, Priority = waiting.Single(mission => mission.Id == id).Priority,
                WaitReason = "NO_AVAILABLE_ROBOT", EstimatedDeliveryAt = evaluation.Deliveries[id].Done, LateReason = evaluation.Reasons.GetValueOrDefault(id)?.Why });

        if (author is null)
            Log(at, "PLAN_AUTO_DRAFTED", $"DispatchPlan:{plan.Id:D}", zone.Id, kind: "draft", text: $"Có kế hoạch mới cho {waiting.Count} nhiệm vụ đang chờ vì {reason.Split(' ')[3]} vừa rảnh. Mở “Kế hoạch điều phối” để phát lệnh.");
        else Log(at, "PLAN_DRAFT_CREATED", $"DispatchPlan:{plan.Id:D}", zone.Id, author);
        for (var i = 0; i < edits.Count; i++) Log(at.AddSeconds(18 + 20 * i), edits[i].Action, $"Mission:{edits[i].Mission.Id:D}", zone.Id, by);
        return (plan, evaluation);

        static decimal Round(double value) => Math.Round((decimal)value, 2);
        int Seconds(DateTime finish) => (int)Math.Max(0, Math.Round((finish - at).TotalSeconds));
    }

    private void AddPlanTrip(DispatchPlan plan, PlannedTrip planned, PlanEvaluation evaluation, PlanningContext planning, DateTime at)
    {
        var trip = new DispatchPlanTrip { Id = Guid.NewGuid(), PlanId = plan.Id, RobotId = planned.RobotId, MapVersionId = planning.Map!.Id, PickupLocationId = planning.LocationsByNode[planned.Pickup],
            Seq = evaluation.Trips.IndexOf(planned) + 1, EstimatedStartAt = at, EstimatedEndAt = planned.Back, EstimatedDistanceM = Math.Round((decimal)planned.DistanceM, 2) };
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
        foreach (var mission in pending.OrderByDescending(mission => mission.Priority).ThenBy(settings.Due).ThenBy(mission => mission.Code, StringComparer.Ordinal)) Place(mission, null);
        for (var better = true; better;)
        {
            better = false;
            foreach (var mission in pending)
            {
                var from = assign.Values.FirstOrDefault(list => list.Contains(mission));
                var before = Cost();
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
                var now = Cost();
                list.Remove(mission);
                if (cost is null || now.CompareTo(cost.Value) < 0) (best, cost) = (list, now);
            }
            best?.Add(mission);
            return best is not null;
        }

        (int, double, double) Cost()
        {
            var plan = planner.Evaluate(assign, false);
            return (plan.Waiting.Count(id => pending.Any(mission => mission.Id == id && mission.Priority == MissionPriority.Urgent)), Math.Round(plan.Late, 6), Math.Round(plan.Sum, 6));
        }
    }

    private async Task<List<Trip>> ReleaseAsync(DispatchPlan plan, PlanEvaluation evaluation, List<Mission> waiting, DateTime at, User by, CancellationToken ct)
    {
        var trips = new List<Trip>();
        var codes = await TripCodesAsync(evaluation.Trips.Count, ct);
        foreach (var planned in evaluation.Trips)
        {
            var missions = planned.Missions.Select(value => waiting.Single(mission => mission.Id == value.Id)).ToList();
            var trip = AddTrip(codes[trips.Count], TripKind.Delivery, machines[planned.RobotId], at, missions, StopsOf(missions), plan, by);
            for (var i = 0; i < missions.Count; i++)
            {
                missions[i].SlotNo = i + 1;
                Move(missions[i], MissionStatus.Assigned, at, by, $"Phát lệnh {plan.PlanCode}");
            }
            LogDispatch(trip, missions.Count, by);
            trips.Add(trip);
        }
        (plan.Status, plan.ReleasedAt, plan.ReleasedByUserId, plan.Version) = (DispatchPlanStatus.Released, at, by.Id, plan.Version + 1);
        Log(at, "PLAN_RELEASED", $"DispatchPlan:{plan.Id:D}", plan.ZoneId, by, "info", $"Operator phát lệnh {plan.PlanCode}: {trips.Count} chuyến chạy cùng lúc");
        if (evaluation.Waiting.Count > 0) Log(at, "PLAN_TASKS_WAITING", $"DispatchPlan:{plan.Id:D}", plan.ZoneId, by, "warn", $"{evaluation.Waiting.Count} nhiệm vụ còn chờ robot rảnh");
        return trips;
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

    /// <summary>TaskCommandService.RedeliverAsync: back to the queue with a higher priority, the failed try is kept.</summary>
    private void Redeliver(Mission mission, DateTime at, User by)
    {
        var trip = mission.Trip!;
        var stop = trip.TripStops.First(value => value.Action == TripStopAction.Drop && value.LocationId == mission.ToLocationId);
        AddAttempt(mission, trip, stop, stop.DepartedAt, "TIMEOUT", at);
        trip.Missions.Remove(mission);
        (mission.TripId, mission.Trip, mission.SlotNo, mission.FailReason, mission.FailNote, mission.PickedUpAt, mission.StartedAt, mission.ReturnedAt) = (null, null, null, null, null, null, null, null);
        if (mission.Priority == MissionPriority.Normal) mission.Priority = MissionPriority.High;
        Move(mission, MissionStatus.Rescheduled, at, by, "Giao lại");
        Log(at, "TASK_REDELIVERED", $"Mission:{mission.Id:D}", mission.ZoneId, by, "info",
            $"Operator đưa {mission.MissionCode} về hàng chờ để giao lại (RESCHEDULED, ưu tiên {(mission.Priority == MissionPriority.Urgent ? "Khẩn" : "Cao")})");
    }

    private void Cancel(Mission mission, DateTime at, User by, string reason)
    {
        Move(mission, MissionStatus.Cancelled, at, by, reason);
        Log(at, "TASK_CANCELLED", $"Mission:{mission.Id:D}", mission.ZoneId, by);
    }
}
