using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Configuration.Services;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Robots.DTOs;
using RobotMissionMS.Business.Features.Robots.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Development;

/// <summary>
/// Khung "Giả lập tình huống" (scnRun of engine.js) on the real system, Development only. What Webots can do is sent to the robot
/// (FAULT OFFLINE, FAULT BATTERY, STOP); the incident itself is recorded directly because detection from robot events is stage 6.
/// Webots cannot be fast-forwarded, so a robot must already be in the needed state.
/// </summary>
public sealed class DevelopmentScenarios(RobotMissionDbContext db, IIncidentCommandService incidents, IRobotService robots, IConfigurationService configuration,
    RobotLiveStore live, RobotLiveCatalog catalog, DevelopmentFixtureState state, TimeProvider clock)
{
    /// <summary>B5: long enough for the Operator to choose before the robot reports again.</summary>
    public const int OfflineSeconds = 60;

    // SCN of engine.js: code, group, label, what the robot must be doing.
    private static readonly (string Code, string Group, string Label, string Need)[] Scenarios =
    [
        ("A1", "A", "A1 · Người nhận vắng (hết giờ ngăn vẫn còn hàng)", "await"), ("A2", "A", "A2 · Khoa lấy hàng nhưng quên bấm nút", "await"),
        ("A3", "A", "A3 · Bấm nút khi ngăn còn hàng", "await"), ("A4", "A", "A4 · Khoa lấy nhầm ngăn của điểm sau", "later"),
        ("A5", "A", "A5 · Điểm lấy chưa xếp đủ hàng", "pickup"),
        ("B1", "B", "B1 · Robot hỏng khi chưa lấy hàng, có robot thay thế", "pickup"), ("B1N", "B", "B1 · Robot hỏng khi chưa lấy hàng, không có robot thay thế", "pickup"),
        ("B2", "B", "B2 · Robot hỏng khi đã lấy hàng", "loaded"),
        ("B3OK", "B", "B3 · Vật cản, robot tự vượt được", "moving"), ("B3F", "B", "B3 · Vật cản, robot không tự xử lý được", "moving"),
        ("B3C", "B", "B3 · Đường đông / tắc", "moving"), ("B3W", "B", "B3 · Robot đi sai hướng", "moving"),
        ("B4", "B", "B4 · Không còn đường đi", "moving"), ("B5", "B", "B5 · Mất kết nối khi đang chạy chuyến", "running"),
        ("B5I", "B", "B5 · Mất kết nối khi đang rảnh", "idle"), ("B6", "B", "B6 · Pin còn 15% giữa chuyến", "running"),
        ("B6C", "B", "B6 · Pin còn 8% giữa chuyến", "running"), ("B7", "B", "B7 · Hai robot gặp nhau trên một đoạn", "moving"),
        ("BI", "B", "Robot rảnh báo lỗi (không chở hàng)", "idle"),
        ("E1", "E", "E1 · Tới giờ lịch mà không có robot", "none"), ("E3", "E", "E3 · AI Scheduler không phản hồi", "none"),
        ("E4", "E", "E4 · MQTT broker ngừng chạy", "none"), ("FILE", "E", "Bệnh viện gửi file mới", "none")
    ];

    private static readonly (string Key, string Name)[] Groups = [("A", "A. Giao nhận hàng"), ("B", "B. Robot gặp sự cố"), ("E", "E. Lịch, sạc, hệ thống")];

    // DOC_ROWS of the mock; "how" says how the row is made with Webots.
    private static readonly (string Code, string Name, string State, string How)[] DocRows =
    [
        ("A1", "Người nhận vắng", "part", "Giả lập “A1” khi robot đang chờ ở khoa; hoặc y tá vắng trong Webots (send_order.py nurse absent), tự phát hiện ở Giai đoạn 6"),
        ("A2", "Lấy hàng nhưng quên bấm nút", "ok", "Robot Webots tự đi khi cảm biến báo ngăn trống, không tạo cảnh báo"),
        ("A3", "Bấm nút khi ngăn còn hàng", "ok", "Robot Webots chỉ đi khi cảm biến báo trống, không tạo cảnh báo"),
        ("A4", "Lấy nhầm ngăn của điểm khác", "prop", "Giả lập: “Khoa lấy nhầm ngăn của điểm sau”"),
        ("A5", "Điểm lấy chưa xếp đủ hàng", "prop", "Giả lập: “Điểm lấy chưa xếp đủ hàng”"),
        ("B1", "Robot hỏng khi chưa lấy hàng", "ok", "Giả lập “Robot báo lỗi” ngay sau khi phát lệnh (robot Webots dừng bằng lệnh STOP)"),
        ("B2", "Robot hỏng khi đã lấy hàng", "ok", "Giả lập “Robot báo lỗi” sau khi robot rời điểm lấy (robot Webots dừng bằng lệnh STOP)"),
        ("B3", "Robot bị chặn đường", "ok", "Giả lập vật cản, đường đông, đi sai hướng; chọn tự xử lý thành công hay thất bại"),
        ("B4", "Không còn đường đi", "prop", "Giả lập: “Không còn đường đi”"),
        ("B5", "Robot mất kết nối", "none", $"Giả lập: “Mất kết nối”, robot Webots mất mạng {OfflineSeconds} giây (FAULT OFFLINE) rồi tự kết nối lại"),
        ("B6", "Pin yếu giữa chuyến", "none", "Giả lập: “Pin còn 15%” (cảnh báo) hoặc “Pin còn 8%” (coi là sự cố); robot Webots nhận FAULT BATTERY"),
        ("B7", "Hai robot gặp nhau trên một đoạn", "none", "Giả lập “B7”: robot đến sau dừng chờ rồi đi tiếp"),
        ("C1–C3", "Dòng import sai, vượt định mức ngăn, món không chở bằng robot", "ok", "Màn Tạo nhiệm vụ, file mẫu có sẵn dòng lỗi"),
        ("C4", "Operator tạo nhầm", "ok", "Hàng chờ: Sửa / Huỷ khi chưa phát lệnh"),
        ("C5", "Không có robot rảnh", "part", "Đơn nằm ở Hàng chờ, điểm ưu tiên tăng theo thời gian chờ"),
        ("E1", "Tới giờ lịch mà không có robot", "none", "Giả lập “E1” (lịch định kỳ đang tắt ở backend)"),
        ("E2", "Trạm sạc đầy", "none", "Robot chờ cổng sạc (màn Trạm sạc)"),
        ("E3", "AI Scheduler không phản hồi", "none", "Giả lập “E3”"),
        ("E4", "MQTT broker ngừng chạy", "none", "Giả lập “E4” (chỉ ghi sự cố, broker vẫn chạy)")
    ];

    private static readonly Dictionary<string, string> Needs = new()
    {
        ["await"] = "robot đang đứng ở khoa chờ lấy hàng", ["later"] = "robot đang chờ ở khoa và còn ngăn của điểm sau",
        ["pickup"] = "robot vừa nhận chuyến, chưa rời điểm lấy", ["loaded"] = "robot đã lấy hàng, đang đi giao",
        ["moving"] = "robot đang di chuyển trong chuyến giao hàng", ["running"] = "robot đang chạy chuyến giao hàng", ["idle"] = "robot đang rảnh ở trạm",
        ["none"] = "không cần chọn robot"
    };

    public static bool Exists(string? code) => Scenarios.Any(item => item.Code == code);

    public async Task<object> DescribeAsync(string? code, string floor, CancellationToken ct)
    {
        var scenario = Scenarios.FirstOrDefault(item => item.Code == code);
        if (scenario.Code is null) scenario = Scenarios.Single(item => item.Code == "B2");
        var need = scenario.Need;
        var ready = need == "none" ? new List<Candidate>() : (await CandidatesAsync(floor, ct)).Where(candidate => Ok(candidate, need)).ToList();
        var hint = $"Cần: {Needs[need]}. " + (need == "none" ? string.Empty
            : ready.Count > 0 ? $"Có {ready.Count} robot đang ở đúng trạng thái."
            : need == "idle" ? "Hiện không có robot rảnh."
            : "Chưa có robot ở đúng thời điểm. Webots không tua nhanh được: lập kế hoạch, phát lệnh rồi tạo tình huống khi robot tới đúng lúc.");
        return new
        {
            scenario = scenario.Code,
            groups = Groups.Select(group => new { label = group.Name, items = Scenarios.Where(item => item.Group == group.Key).Select(item => new { code = item.Code, label = item.Label }).ToList() }).ToList(),
            needsRobot = need != "none",
            autoLabel = "Tự chọn",
            ready = ready.Select(candidate => new { id = candidate.Code, label = Label(candidate) }).ToList(),
            forward = Array.Empty<object>(),
            hint,
            docRows = DocRows.Select(row =>
            {
                var (label, tone) = FrontendIncidentMapper.DocState(row.State);
                return new { code = row.Code, name = row.Name, state = label, tone, how = row.How };
            }).ToList()
        };
    }

    /// <summary>scnRun of engine.js. Returns the code of the incident raised (null when none) and the notices.</summary>
    public async Task<(string? IncidentId, IReadOnlyList<IncidentMessage> Messages)> RunAsync(string code, string? robotId, Guid actorId, string floor, CancellationToken ct)
    {
        var scenario = Scenarios.Single(item => item.Code == code);
        var need = scenario.Need;
        Candidate? robot = null;
        if (need != "none")
        {
            var candidates = (await CandidatesAsync(floor, ct)).Where(candidate => Ok(candidate, need)).ToList();
            var wantsSpare = code == "B1";
            robot = candidates.FirstOrDefault(candidate => candidate.Code == robotId)
                ?? candidates.FirstOrDefault(candidate => !wantsSpare || candidate.HasSpare) ?? candidates.FirstOrDefault();
            if (robot is null)
                return (null, [new IncidentMessage(need == "idle" ? "Không có robot rảnh ở trạm để giả lập"
                    : "Chưa có robot ở trạng thái cần thiết. Lập kế hoạch, phát lệnh rồi thử lại khi robot tới đúng lúc (Webots không tua nhanh được).", "crit")]);
        }

        var messages = new List<IncidentMessage>();
        RaiseIncidentRequest? raise = null;
        var id = robot?.Robot.Id;
        switch (code)
        {
            case "A1":
            {
                var stop = CurrentStop(robot!);
                var left = (robot!.View.Await?.Cells ?? []).Where(cell => !cell.Empty && cell.TaskId is not null).ToList();
                var missions = robot.Trip!.Missions.Where(mission => left.Any(cell => cell.TaskId == mission.MissionCode)).ToList();
                var waited = stop?.ArrivedAt is { } arrived ? (int)(Now - arrived).TotalSeconds : 0;
                raise = new RaiseIncidentRequest
                {
                    Type = "NOT_RECEIVED", RobotId = id, Alert = true, Cargo = IncidentCargoState.Onboard, MissionIds = missions.Select(mission => mission.Id).ToList(),
                    StopLocationCode = stop?.Location.Code, Proposal = IncidentAction.GoOn,
                    Why = $"{stop?.Location.Name} chưa lấy hàng sau {waited / 60}:{waited % 60:00}, cảm biến {string.Join(", ", left.Select(cell => $"ngăn {cell.Slot}"))} vẫn còn hàng"
                };
                break;
            }
            case "A2":
                messages.Add(new IncidentMessage($"{robot!.Code}: khoa lấy hàng nhưng quên bấm nút, robot tự đi khi cảm biến báo ngăn trống (A2)", string.Empty));
                break;
            case "A3":
                messages.Add(new IncidentMessage($"{robot!.Code}: robot Webots chỉ rời khoa khi cảm biến báo ngăn trống, bấm nút khi ngăn còn hàng không làm robot đi (A3)", string.Empty));
                break;
            case "A4":
            {
                var stop = CurrentStop(robot!)!;
                var taken = Later(robot!).First();
                raise = new RaiseIncidentRequest
                {
                    Type = "WRONG_SLOT", RobotId = id, Alert = true, Cargo = IncidentCargoState.Onboard, MissionIds = [taken.Id], StopLocationCode = stop.Location.Code,
                    Proposal = IncidentAction.Human, Why = $"ngăn {taken.SlotNo} ({taken.MissionCode} của {taken.ToLocation?.Name}) bị lấy ra ở {stop.Location.Name}"
                };
                break;
            }
            case "A5":
            {
                var missing = robot!.Trip!.Missions.Where(mission => mission.Status == MissionStatus.Assigned).OrderBy(mission => mission.SlotNo).Last();
                raise = new RaiseIncidentRequest
                {
                    Type = "PICKUP_SHORT", RobotId = id, Alert = true, Cargo = IncidentCargoState.Pickup, MissionIds = [missing.Id], Proposal = IncidentAction.WaitMore,
                    Why = $"hết thời gian xếp hàng mà ngăn {missing.SlotNo} chưa có hàng"
                };
                break;
            }
            case "B1":
                if (!robot!.HasSpare) messages.Add(new IncidentMessage("Hiện không có robot cùng loại rảnh: kết quả sẽ giống B1 không có robot thay thế", "crit"));
                raise = new RaiseIncidentRequest { Type = "FAULT", RobotId = id, StopRobot = true };
                break;
            case "B1N":
                raise = new RaiseIncidentRequest { Type = "FAULT", RobotId = id, StopRobot = true, IgnoreSpare = true };
                break;
            case "B2" or "BI":
                raise = new RaiseIncidentRequest { Type = "FAULT", RobotId = id, StopRobot = true };
                break;
            case "B3OK" or "B3F" or "B3C" or "B3W":
                raise = new RaiseIncidentRequest
                {
                    Type = code switch { "B3C" => "CONGESTION", "B3W" => "WRONG_WAY", _ => "OBSTACLE" }, RobotId = id, SelfFixSucceeds = code != "B3F"
                };
                break;
            case "B4":
                raise = new RaiseIncidentRequest { Type = "NO_ROUTE", RobotId = id, StopRobot = true };
                break;
            case "B5" or "B5I":
                raise = new RaiseIncidentRequest { Type = "DISCONNECTED", RobotId = id };
                break;
            case "B6":
                raise = new RaiseIncidentRequest
                {
                    Type = "LOW_BATTERY", RobotId = id, Alert = true, Proposal = IncidentAction.Notify,
                    Why = $"pin còn 15% khi đang chạy chuyến {robot!.Trip!.TripCode}; robot vẫn chạy nốt chuyến rồi về sạc"
                };
                break;
            case "B6C":
                raise = new RaiseIncidentRequest
                {
                    Type = "LOW_BATTERY", RobotId = id, AsFault = true, RobotError = true,
                    Notes = ["Pin dưới 10%: coi là sự cố, xử lý như robot hỏng"]
                };
                break;
            case "B7":
            {
                var other = (await CandidatesAsync(floor, ct)).FirstOrDefault(candidate => candidate.Code != robot!.Code && candidate.View.IsConnected
                    && candidate.View.DisplayState is "moving" or "returning");
                raise = new RaiseIncidentRequest
                {
                    Type = "MEET", RobotId = id, SelfFixSucceeds = true,
                    Notes = [other is not null
                        ? $"Gặp {other.Code} trên cùng đoạn hành lang: robot đến sau dừng chờ rồi đi tiếp"
                        : "Gặp một robot khác trên cùng đoạn hành lang: robot đến sau dừng chờ rồi đi tiếp"]
                };
                break;
            }
            case "E1":
            {
                var schedule = await db.MissionSchedules.AsNoTracking().Where(value => value.Zone.Code == floor).OrderBy(value => value.ScheduleCode).Select(value => value.ScheduleCode).FirstOrDefaultAsync(ct);
                var wait = (await configuration.GetAsync(ct)).ScheduleMaxWaitMinutes;
                var zone = await db.Zones.AsNoTracking().Where(value => value.Code == floor).Select(value => (Guid?)value.Id).SingleOrDefaultAsync(ct);
                raise = new RaiseIncidentRequest { Type = "SCHEDULE_LATE", Alert = true, Proposal = IncidentAction.Notify, ZoneId = zone, Why = $"lịch {schedule} tới giờ nhưng robot đúng loại đều bận quá {wait} phút" };
                break;
            }
            case "FILE":
            {
                // A copy of the fullest sample file (12 good rows, 2 deliberate errors) arrives now; HospitalFileArrivalWorker announces it.
                var source = await db.HospitalFiles.AsNoTracking().OrderByDescending(value => value.RowCount).ThenBy(value => value.ReceivedAt).FirstOrDefaultAsync(ct);
                if (source is null) return (null, [new IncidentMessage("Chưa có file bệnh viện mẫu (chạy Seeder --demo)", "crit")]);
                var at = Now;
                var content = AsNewFile(source.Content, VietnamTime.Local(source.ReceivedAt), VietnamTime.Local(at));
                db.HospitalFiles.Add(new HospitalFile
                {
                    Id = Guid.NewGuid(), FileName = $"yeu-cau-bo-sung-{VietnamTime.Local(at):HH'h'mm}.xlsx", SenderName = source.SenderName, Content = content,
                    SizeBytes = content.Length, ContentType = source.ContentType, RowCount = source.RowCount, ReceivedAt = at
                });
                break;
            }
            case "E3":
                state.Update(new DevelopmentStatePatch { AiDown = true });
                raise = new RaiseIncidentRequest { Type = "AI_DOWN" };
                messages.Add(new IncidentMessage("AI Scheduler không phản hồi: lần lập kế hoạch sau dùng thuật toán dự phòng", string.Empty));
                break;
            case "E4":
                raise = new RaiseIncidentRequest { Type = "BROKER_DOWN", Alert = true, Proposal = IncidentAction.BrokerUp, Why = "mọi robot cùng mất kết nối một lúc, không nhận được heartbeat nào" };
                break;
        }

        string? incidentId = null;
        if (raise is not null)
        {
            var result = await incidents.RaiseAsync(raise with { ScenarioCode = code, ActorUserId = actorId }, ct);
            if (!result.IsSuccess) return (null, [new IncidentMessage("Không tạo được tình huống này", "crit")]);
            incidentId = result.Code;
            messages.AddRange(result.Messages);
        }
        // What Webots can simulate is sent to the robot itself.
        var fault = code switch
        {
            "B5" or "B5I" => new Dictionary<string, object> { ["fault"] = "OFFLINE", ["seconds"] = OfflineSeconds },
            "B6" => new Dictionary<string, object> { ["fault"] = "BATTERY", ["value"] = 15 },
            "B6C" => new Dictionary<string, object> { ["fault"] = "BATTERY", ["value"] = 8 },
            _ => null
        };
        var now = Now;
        if (fault is not null && await db.Robots.SingleOrDefaultAsync(value => value.Id == id, ct) is { } target)
            db.RobotCommandOutbox.Add(RobotCommands.Create(target, "FAULT", now, fault));
        db.ActivityLogs.Add(new ActivityLog { UserId = actorId, Timestamp = now, Action = "DEV_SCENARIO_RUN", TargetObject = $"Scenario:{code}{(robot is null ? string.Empty : ":" + robot.Code)}" });
        await db.SaveChangesAsync(ct);
        return (incidentId, messages);
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The same rows as a new file of the hospital. Every "HanGiao" (HH:mm) cell stays as far after <paramref name="arrival"/> as it was after
    /// <paramref name="sourceArrival"/>, otherwise the copy would arrive already late; cells that are empty or not a time are left as they are.
    /// Every "MaYeuCau" gets the arrival time behind it: with the old codes the import would ask about rows that were imported already.
    /// </summary>
    public static byte[] AsNewFile(byte[] workbookBytes, DateTimeOffset sourceArrival, DateTimeOffset arrival)
    {
        using var input = new MemoryStream(workbookBytes);
        using var workbook = new ClosedXML.Excel.XLWorkbook(input);
        foreach (var sheet in workbook.Worksheets)
        {
            var title = sheet.CellsUsed().FirstOrDefault(cell => cell.GetString().Trim() == "HanGiao");
            if (title is null) continue;
            for (var row = title.Address.RowNumber + 1; row <= sheet.LastRowUsed()!.RowNumber(); row++)
            {
                var cell = sheet.Cell(row, title.Address.ColumnNumber);
                if (!TimeOnly.TryParseExact(cell.GetString().Trim(), "HH:mm", out var due)) continue;
                var after = due.ToTimeSpan() - sourceArrival.TimeOfDay;
                if (after < TimeSpan.Zero) after += TimeSpan.FromDays(1);
                cell.SetValue(arrival.Add(after).ToString("HH:mm"));
            }
            if (sheet.CellsUsed().FirstOrDefault(cell => cell.GetString().Trim() == "MaYeuCau") is not { } codes) continue;
            for (var row = codes.Address.RowNumber + 1; row <= sheet.LastRowUsed()!.RowNumber(); row++)
                if (sheet.Cell(row, codes.Address.ColumnNumber) is var code && code.GetString().Trim() is { Length: > 0 } old) code.SetValue($"{old}-{arrival:HHmm}");
        }
        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }

    private sealed record Candidate(RobotListItemResponse Robot, FrontendRobot View, Trip? Trip, bool HasSpare)
    {
        public string Code => Robot.RobotCode;
    }

    private async Task<List<Candidate>> CandidatesAsync(string floor, CancellationToken ct)
    {
        var result = await robots.GetRobotsAsync(new RobotListQuery(), floor, ct);
        if (!result.IsSuccess) return [];
        var list = result.Response!;
        var ids = list.Select(robot => robot.Id).ToList();
        var trips = await db.Trips.AsNoTracking().Include(trip => trip.TripStops).ThenInclude(stop => stop.Location)
            .Include(trip => trip.Missions).ThenInclude(mission => mission.ToLocation)
            .Where(trip => ids.Contains(trip.RobotId) && (trip.Status == TripStatus.Dispatched || trip.Status == TripStatus.InProgress)).AsSplitQuery().ToListAsync(ct);
        var views = list.Select(robot => (Robot: robot, View: robot.ToFrontendRobot(live.Find(robot.RobotCode), catalog))).ToList();
        // A free robot of the same type for B1 (spare() of engine.js).
        bool Spare(RobotListItemResponse robot) => views.Any(other => other.Robot.Id != robot.Id && other.Robot.Type == robot.Type && other.Robot.State == "AVAILABLE"
            && other.View.IsConnected && other.Robot.ActiveTripCode is null && other.Robot.IncidentCode is null && other.View.Battery >= catalog.LowBatteryPercent);
        return views.Select(value => new Candidate(value.Robot, value.View, trips.Where(trip => trip.RobotId == value.Robot.Id).MaxBy(trip => trip.CreatedAt), Spare(value.Robot))).ToList();
    }

    // scnOk() of engine.js.
    private static bool Ok(Candidate candidate, string need)
    {
        var view = candidate.View;
        if (!view.IsConnected || view.Suspended) return false;
        if (need == "idle") return view.DisplayState == "idle" && candidate.Trip is null && candidate.Robot.IncidentCode is null;
        if (need == "none") return true;
        if (candidate.Robot.IncidentCode is not null || candidate.Trip is not { Kind: TripKind.Delivery or TripKind.Reassign } trip) return false;
        var stops = trip.TripStops.OrderBy(stop => stop.Seq).ToList();
        var pickup = stops.FirstOrDefault(stop => stop.Action == TripStopAction.Pickup);
        var current = stops.FirstOrDefault(stop => stop.Status is not (TripStopStatus.Done or TripStopStatus.Skipped));
        return need switch
        {
            "running" => view.DisplayState is "moving" or "stopped",
            "moving" => view.DisplayState == "moving",
            "pickup" => pickup is not null && pickup.Status != TripStopStatus.Done && current == pickup,
            "loaded" => pickup is { Status: TripStopStatus.Done } && view.DisplayState == "moving" && stops.Any(stop => stop.Action == TripStopAction.Drop && stop.Status != TripStopStatus.Done),
            "await" => view.Await is { } wait && wait.Cells.Any(cell => !cell.Empty) && CurrentStop(candidate) is not null,
            "later" => Ok(candidate, "await") && Later(candidate).Count > 0,
            _ => false
        };
    }

    /// <summary>The department where the robot waits now.</summary>
    private static TripStop? CurrentStop(Candidate candidate) => candidate.Trip?.TripStops
        .FirstOrDefault(stop => stop.Action == TripStopAction.Drop && stop.Location.Code == candidate.View.Await?.Department);

    /// <summary>Loaded compartments of the departments after the current one.</summary>
    private static List<Mission> Later(Candidate candidate)
    {
        if (CurrentStop(candidate) is not { } current) return [];
        var later = candidate.Trip!.TripStops.Where(stop => stop.Seq > current.Seq && stop.Action == TripStopAction.Drop).Select(stop => stop.LocationId).ToHashSet();
        return candidate.Trip.Missions.Where(mission => mission.ToLocationId is { } to && later.Contains(to) && mission.Status == MissionStatus.InProgress)
            .OrderBy(mission => mission.SlotNo).ToList();
    }

    private static string Label(Candidate candidate)
    {
        var view = candidate.View;
        var state = view.DisplayState switch
        {
            "moving" => "đang đi", "stopped" => "đang dừng", "returning" => "về trạm", "idle" => "rảnh", "charging" => "đang sạc",
            "maintenance" => "bảo trì", "fault" => "lỗi", "suspended" => "tạm ngưng", _ => view.DisplayState
        };
        var trip = candidate.Trip;
        var cargo = trip is null ? null : trip.Kind is TripKind.Waste or TripKind.Clean ? "chuyến định kỳ"
            : trip.TripStops.Any(stop => stop.Action == TripStopAction.Pickup && stop.Status == TripStopStatus.Done) ? "hàng đã lên robot" : "hàng còn ở điểm lấy";
        return $"{candidate.Code} · {candidate.Robot.Floor} · {state}{(view.IsConnected ? string.Empty : " · mất kết nối")}{(trip is null ? string.Empty : $" · {trip.TripCode} {cargo}")}";
    }
}
