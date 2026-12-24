using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Seeder;

/// <summary>Values copied from the frontend (capstone-project/src/legacy/engine.js, docs/04). Frontend is the standard.</summary>
internal static class ReferenceCatalog
{
    /// <summary>Marker of the first seed (map v1). Do not change: it identifies data the seeder may replace.</summary>
    internal const string LegacyMarker = "RMMS development reference seed v1; prototype assumptions, not approved production data.";
    /// <summary>Marker of the second seed (straight corridor). Do not change: it identifies data the seeder may replace.</summary>
    internal const string MarkerV2 = "RMMS reference seed v2; values from frontend engine.js.";
    /// <summary>Marker of the third seed (corridors with turns, stops in the middle of rooms). Do not change.</summary>
    internal const string MarkerV3 = "RMMS reference seed v3; hospital floors with turning corridors.";
    /// <summary>Marker of the current seed (room stops just inside the door). Change it whenever the seeded map changes, so old databases get the new map.</summary>
    internal const string Marker = "RMMS reference seed v4; room stops just inside the door.";
    /// <summary>Earlier seed markers: data with one of these may be replaced by the current seed.</summary>
    internal static readonly string[] OlderMarkers = [LegacyMarker, MarkerV2, MarkerV3];

    internal sealed record RobotTypeSpec(string Code, string Name, int Slots, string ColorHex, string Description, int? LengthCm,
        int? WidthCm, int? HeightCm, int? SlotLiters, decimal? SlotKg, decimal Payload, string PayloadUnit, decimal Speed, string StationType, string HomeLabel);

    internal static readonly RobotTypeSpec[] RobotTypes =
    [
        new("MED_CART", "Xe thuốc", 4, "#2563EB", "Giao thuốc và chở mẫu xét nghiệm", 40, 30, 20, 24, 5m, 20m, "kg", 1.0m, "STANDARD", "Phòng thuốc"),
        new("SUPPLY_CART", "Xe vật tư", 3, "#16A34A", "Giao vật tư y tế", 60, 40, 30, 72, 10m, 30m, "kg", 0.7m, "STANDARD", "Kho vật tư"),
        new("WASTE_CART", "Xe gom rác", 0, "#D97706", "Gom rác theo lịch, không gom đồ vải bẩn", null, null, null, null, null, 40m, "kg", 0.7m, "STANDARD", "Trạm rác"),
        new("CLEAN_BOT", "Robot lau hành lang", 0, "#9333EA", "Lau hành lang theo lịch", null, null, null, null, null, 12m, "L", 0.5m, "CLEAN", "Trạm CLEAN cuối hành lang")
    ];

    internal sealed record MissionTypeSpec(string Code, string Name, string Robot, LocationKind? Pickup, int WaitSeconds, string Description);

    internal static readonly MissionTypeSpec[] MissionTypes =
    [
        new("MEDICINE_DELIVERY", "Giao thuốc", "MED_CART", LocationKind.Pharmacy, 180, "Từ phòng thuốc tới các khoa"),
        new("SUPPLY_DELIVERY", "Giao vật tư", "SUPPLY_CART", LocationKind.Storage, 300, "Từ kho vật tư tới các khoa"),
        new("SPECIMEN_TRANSPORT", "Chở mẫu xét nghiệm", "MED_CART", LocationKind.Specimen, 120, "Từ phòng thu mẫu tới phòng xét nghiệm cùng tầng"),
        new("WASTE_COLLECTION", "Gom rác", "WASTE_CART", null, 0, "Đi qua mọi điểm gom rác của tầng rồi về trạm rác"),
        new("CORRIDOR_CLEANING", "Lau hành lang", "CLEAN_BOT", null, 0, "Đi qua mọi đoạn hành lang của tầng")
    ];

    internal sealed record ItemSpec(string Code, string Mission, string Name, string Unit, string Packaging, decimal Kg, int Capacity, string LimitNote)
    {
        internal string LimitReason => LimitNote == "Thể tích ngăn" ? "VOLUME" : LimitNote.StartsWith("Khối lượng") ? "WEIGHT" : "POLICY";
    }

    internal static readonly ItemSpec[] Items =
    [
        new("TH-PARA", "MEDICINE_DELIVERY", "Paracetamol 500 mg", "hộp", "hộp 10 vỉ × 10 viên", 0.10m, 30, "Thể tích ngăn"),
        new("TH-AMOX", "MEDICINE_DELIVERY", "Amoxicillin 500 mg", "hộp", "hộp 10 vỉ × 10 viên", 0.12m, 30, "Thể tích ngăn"),
        new("TH-CEFT", "MEDICINE_DELIVERY", "Ceftriaxone 1 g (tiêm)", "lọ", "lọ bột pha tiêm", 0.03m, 60, "Khay chia ô 60 lọ"),
        new("TH-NACL", "MEDICINE_DELIVERY", "NaCl 0,9% 500 ml", "chai", "chai nhựa 500 ml", 0.55m, 8, "Khối lượng (≤ 5 kg/ngăn)"),
        new("TH-INSU", "MEDICINE_DELIVERY", "Insulin bút tiêm", "bút", "bút 3 ml, kèm túi giữ lạnh", 0.04m, 20, "Túi giữ lạnh chiếm chỗ"),
        new("TH-NORA", "MEDICINE_DELIVERY", "Noradrenalin 1 mg/ml", "ống", "ống thuỷ tinh 4 ml", 0.01m, 50, "Khay chống sốc 50 ô"),
        new("TH-SALB", "MEDICINE_DELIVERY", "Salbutamol khí dung", "hộp", "hộp 20 ống 2,5 ml", 0.15m, 20, "Thể tích ngăn"),
        new("XN-MAU", "SPECIMEN_TRANSPORT", "Ống mẫu máu", "ống", "ống 4 ml có nắp", 0.01m, 40, "Giá đỡ 40 lỗ"),
        new("XN-KHIMAU", "SPECIMEN_TRANSPORT", "Ống khí máu (kèm đá)", "ống", "ống trong túi đá", 0.15m, 10, "Hộp giữ lạnh 10 ô"),
        new("XN-NTIEU", "SPECIMEN_TRANSPORT", "Lọ nước tiểu", "lọ", "lọ 60 ml có nắp", 0.08m, 20, "Giá đỡ 20 lỗ"),
        new("VT-GANG-S", "SUPPLY_DELIVERY", "Găng tay khám size S", "hộp", "hộp 100 chiếc", 0.55m, 15, "Thể tích ngăn"),
        new("VT-GANG-M", "SUPPLY_DELIVERY", "Găng tay khám size M", "hộp", "hộp 100 chiếc", 0.55m, 15, "Thể tích ngăn"),
        new("VT-GAC", "SUPPLY_DELIVERY", "Gạc vô khuẩn 10 × 10 cm", "gói", "gói 10 miếng", 0.05m, 80, "Thể tích ngăn"),
        new("VT-BOM5", "SUPPLY_DELIVERY", "Bơm tiêm 5 ml", "hộp", "hộp 100 cái", 0.9m, 10, "Khối lượng (≤ 10 kg/ngăn)"),
        new("VT-TBANG", "SUPPLY_DELIVERY", "Bộ dụng cụ thay băng", "bộ", "bộ tiệt khuẩn đóng túi", 0.4m, 20, "Thể tích ngăn"),
        new("VT-KTRANG", "SUPPLY_DELIVERY", "Khẩu trang y tế", "hộp", "hộp 50 cái", 0.25m, 24, "Thể tích ngăn")
    ];

    internal static readonly (string Code, string Name, string Description)[] Floors =
    [
        ("F2", "Tầng 2 — Khối Nội", "Nội tổng hợp, Nhi, Hồi sức, Tim mạch"),
        ("F3", "Tầng 3 — Khối Ngoại", "Ngoại, Sản, Tai Mũi Họng, Chấn thương chỉnh hình")
    ];

    internal const double MapWidthM = 102, MapHeightM = 44, CorridorYM = 23;

    internal sealed record LocationSpec(string Code, string Name, LocationKind Kind, int PxX, int PxY, int? RoomPxX, int? RoomPxY, int Ports, int? RoomPxW = null, int? RoomPxH = null)
    {
        internal double X => PxX / 10.0;
        internal double Y => (440 - PxY) / 10.0;
        internal double? RectX => RoomPxX / 10.0;
        internal double? RectY => RoomPxY is null ? null : (440 - RoomPxY.Value - (RoomPxH ?? 160)) / 10.0;
        internal double? RectW => RoomPxW / 10.0;
        internal double? RectH => RoomPxH / 10.0;
        internal bool IsStation => Kind is LocationKind.Charger or LocationKind.CleanStation;
    }

    /// <summary>How far inside the door wall a robot stops in a room (px, 10 px = 1 m): out of the way of beds, room for a nurse to reach the cart.</summary>
    internal const int DoorStopInsetPx = 8;

    /// <summary>A room whose stop waits just inside the door, in the middle of the wall named by door (N = top of the pixel frame, S = bottom, W = left, E = right).</summary>
    private static LocationSpec Room(string code, string name, LocationKind kind, int x, int y, int w, int h, char door)
    {
        var (stopX, stopY) = door switch
        {
            'N' => (x + w / 2, y + DoorStopInsetPx),
            'S' => (x + w / 2, y + h - DoorStopInsetPx),
            'W' => (x + DoorStopInsetPx, y + h / 2),
            'E' => (x + w - DoorStopInsetPx, y + h / 2),
            _ => throw new ArgumentOutOfRangeException(nameof(door), door, "Door side must be N, S, W or E.")
        };
        return new(code, name, kind, stopX, stopY, x, y, 0, w, h);
    }

    private static LocationSpec Point(string code, string name, LocationKind kind, int x, int y, int ports = 0) 
        => new(code, name, kind, x, y, null, null, ports);

    internal static LocationSpec[] Locations(string floor) => floor == "F2" ? F2 : F3;

    // Pixel frame 1020 × 440 (10 px = 1 m, y grows downwards). Corridors run between the rooms, never through them.
    private static readonly LocationSpec[] F2 =
    [
        Room("F2-PHARM", "Phòng thuốc", LocationKind.Pharmacy, 50, 50, 180, 140, 'S'),
        Room("F2-WARD-A", "Khoa Nội A", LocationKind.Dept, 280, 50, 160, 140, 'S'),
        Room("F2-WARD-B", "Khoa Nội B", LocationKind.Dept, 490, 50, 160, 140, 'S'),
        Room("F2-PEDS", "Khoa Nhi", LocationKind.Dept, 700, 50, 160, 140, 'S'),
        Room("F2-STORE", "Kho vật tư", LocationKind.Storage, 900, 50, 120, 140, 'S'),
        Room("F2-ICU", "Hồi sức tích cực", LocationKind.Dept, 50, 230, 170, 160, 'N'),
        Room("F2-CARD", "Khoa Tim mạch", LocationKind.Dept, 280, 230, 160, 160, 'N'),
        Room("F2-BLOOD", "Phòng lấy máu", LocationKind.Specimen, 490, 230, 140, 100, 'S'),
        Room("F2-LAB", "Phòng xét nghiệm", LocationKind.Dept, 660, 230, 160, 100, 'S'),
        Room("F2-SURG", "Khoa Ngoại tổng hợp", LocationKind.Dept, 450, 350, 150, 80, 'N'),
        Room("F2-RESP", "Khoa Hô hấp", LocationKind.Dept, 630, 350, 150, 80, 'N'),
        Room("F2-WASTE", "Trạm rác", LocationKind.WasteStation, 870, 230, 150, 200, 'W'),
        Point("F2-CS-PH", "Sạc · Phòng thuốc", LocationKind.Charger, 80, 80, 2),
        Point("F2-CS-ST", "Sạc · Kho vật tư", LocationKind.Charger, 990, 80, 1),
        Point("F2-CS-WS", "Sạc · Trạm rác", LocationKind.Charger, 990, 400, 1),
        Point("F2-CLEAN", "Trạm CLEAN cuối hành lang", LocationKind.CleanStation, 985, 222, 1),
        Point("F2-WP-1", "Rác · Nội A", LocationKind.WastePoint, 400, 198),
        Point("F2-WP-2", "Rác · Nội B", LocationKind.WastePoint, 610, 198),
        Point("F2-WP-3", "Rác · Nhi", LocationKind.WastePoint, 820, 198),
        Point("F2-WP-4", "Rác · Hồi sức", LocationKind.WastePoint, 200, 222),
        Point("F2-WP-5", "Rác · Ngoại", LocationKind.WastePoint, 580, 345),
        Point("F2-COR-1", "Hành lang đoạn 1", LocationKind.Corridor, 30, 210),
        Point("F2-COR-2", "Hành lang đoạn 2", LocationKind.Corridor, 465, 210),
        Point("F2-COR-3", "Hành lang đoạn 3", LocationKind.Corridor, 845, 210),
        Point("F2-COR-4", "Hành lang đoạn 4", LocationKind.Corridor, 1000, 210),
        Point("F2-COR-5", "Hành lang đoạn 5", LocationKind.Corridor, 465, 340),
        Point("F2-COR-6", "Hành lang đoạn 6", LocationKind.Corridor, 845, 340)
    ];

    private static readonly LocationSpec[] F3 =
    [
        Room("F3-SURG-A", "Khoa Ngoại A", LocationKind.Dept, 50, 50, 170, 140, 'S'),
        Room("F3-SURG-B", "Khoa Ngoại B", LocationKind.Dept, 270, 50, 170, 140, 'S'),
        Room("F3-PHARM", "Phòng thuốc", LocationKind.Pharmacy, 490, 50, 180, 140, 'S'),
        Room("F3-OBS", "Khoa Sản", LocationKind.Dept, 720, 50, 160, 140, 'S'),
        Room("F3-ENT", "Tai Mũi Họng", LocationKind.Dept, 920, 50, 100, 140, 'S'),
        Room("F3-ORTHO", "Chấn thương chỉnh hình", LocationKind.Dept, 770, 350, 120, 80, 'N'),
        Room("F3-OR", "Phòng mổ", LocationKind.Dept, 50, 230, 170, 160, 'N'),
        Room("F3-RECOV", "Phòng hồi tỉnh", LocationKind.Dept, 270, 230, 170, 160, 'N'),
        Room("F3-STORE", "Kho vật tư", LocationKind.Storage, 490, 230, 180, 100, 'S'),
        Room("F3-ENDO", "Phòng nội soi", LocationKind.Dept, 450, 350, 150, 80, 'N'),
        Room("F3-XRAY", "Chẩn đoán hình ảnh", LocationKind.Dept, 620, 350, 130, 80, 'N'),
        Room("F3-WASTE", "Trạm rác", LocationKind.WasteStation, 910, 230, 110, 200, 'N'),
        Point("F3-CS-PH", "Sạc · Phòng thuốc", LocationKind.Charger, 640, 80, 2),
        Point("F3-CS-ST", "Sạc · Kho vật tư", LocationKind.Charger, 640, 300, 1),
        Point("F3-CS-WS", "Sạc · Trạm rác", LocationKind.Charger, 990, 400, 1),
        Point("F3-CLEAN", "Trạm CLEAN đầu hành lang", LocationKind.CleanStation, 40, 222, 1),
        Point("F3-WP-1", "Rác · Ngoại A", LocationKind.WastePoint, 190, 198),
        Point("F3-WP-2", "Rác · Ngoại B", LocationKind.WastePoint, 410, 198),
        Point("F3-WP-3", "Rác · Sản", LocationKind.WastePoint, 850, 198),
        Point("F3-WP-4", "Rác · ENT", LocationKind.WastePoint, 990, 198),
        Point("F3-WP-5", "Rác · Phòng mổ", LocationKind.WastePoint, 190, 222),
        Point("F3-COR-1", "Hành lang đoạn 1", LocationKind.Corridor, 20, 210),
        Point("F3-COR-2", "Hành lang đoạn 2", LocationKind.Corridor, 465, 210),
        Point("F3-COR-3", "Hành lang đoạn 3", LocationKind.Corridor, 790, 210),
        Point("F3-COR-4", "Hành lang đoạn 4", LocationKind.Corridor, 1000, 210),
        Point("F3-COR-5", "Hành lang đoạn 5", LocationKind.Corridor, 465, 340),
        Point("F3-COR-6", "Hành lang đoạn 6", LocationKind.Corridor, 790, 340),
        Point("F3-COR-7", "Hành lang đoạn 7", LocationKind.Corridor, 900, 340)
    ];

    /// <summary>Straight corridor pieces between two corridor points (horizontal or vertical). Each room joins the nearest one at a right angle.</summary>
    internal static (string From, string To)[] Corridors(string floor) => floor == "F2"
        ? [("F2-COR-1", "F2-COR-2"), ("F2-COR-2", "F2-COR-3"), ("F2-COR-3", "F2-COR-4"), ("F2-COR-2", "F2-COR-5"), ("F2-COR-5", "F2-COR-6"), ("F2-COR-6", "F2-COR-3")]
        : [("F3-COR-1", "F3-COR-2"), ("F3-COR-2", "F3-COR-3"), ("F3-COR-3", "F3-COR-4"), ("F3-COR-2", "F3-COR-5"), ("F3-COR-5", "F3-COR-6"), ("F3-COR-6", "F3-COR-3"), ("F3-COR-6", "F3-COR-7")];

    internal static readonly (string Mission, string Floor, string Location)[] Pickups =
    [
        ("MEDICINE_DELIVERY", "F2", "F2-PHARM"), ("MEDICINE_DELIVERY", "F3", "F3-PHARM"),
        ("SUPPLY_DELIVERY", "F2", "F2-STORE"), ("SUPPLY_DELIVERY", "F3", "F3-STORE"),
        ("SPECIMEN_TRANSPORT", "F2", "F2-BLOOD")
    ];

    internal static readonly (string Code, string Type, string Floor, string Home, int Battery)[] Robots =
    [
        ("MED-01", "MED_CART", "F2", "F2-CS-PH", 86), ("MED-02", "MED_CART", "F2", "F2-CS-PH", 64),
        ("SUP-01", "SUPPLY_CART", "F2", "F2-CS-ST", 91), ("WASTE-01", "WASTE_CART", "F2", "F2-CS-WS", 77),
        ("CLEAN-01", "CLEAN_BOT", "F2", "F2-CLEAN", 58), ("MED-03", "MED_CART", "F3", "F3-CS-PH", 93),
        ("SUP-02", "SUPPLY_CART", "F3", "F3-CS-ST", 72), ("WASTE-02", "WASTE_CART", "F3", "F3-CS-WS", 81),
        ("CLEAN-02", "CLEAN_BOT", "F3", "F3-CLEAN", 49)
    ];

    internal static readonly (string Username, string FullName, string Role, string? Floor, bool Active, bool Fixed)[] Accounts =
    [
        ("Admin12345", "Nguyễn Quốc Bảo", "ADMIN", null, true, true),
        ("Supervisor1", "Lê Văn Hùng", "SUPERVISOR", null, true, false),
        ("Operator1", "Trần Thị Mai", "OPERATOR", "F2", true, false),
        ("Operator2", "Phạm Văn Khoa", "OPERATOR", "F3", true, false),
        ("Operator3", "Đỗ Thị Lan", "OPERATOR", "F2", false, false)
    ];

    internal static readonly (string Key, string Value)[] Settings =
    [
        ("Battery.MinDispatchPercent", "20"), ("Battery.ChargeCompletePercent", "90"),
        ("Battery.WarningPercent", "20"), ("Battery.CriticalPercent", "10"),
        ("Pickup.LoadingSeconds", "60"), ("Robot.HeartbeatTimeoutSeconds", "5"),
        ("Incident.OperatorWaitSeconds", "120"), ("Schedule.MaxWaitMinutes", "15"),
        ("Queue.NormalPriority", "10"), ("Queue.HighPriority", "30"), ("Queue.UrgentPriority", "60"),
        ("Queue.WaitStepMinutes", "3"), ("Queue.MaxWaitBonus", "20"), ("Queue.RedeliveryBonus", "15"),
        ("Scheduler.NormalWeight", "1"), ("Scheduler.HighWeight", "3"), ("Scheduler.UrgentWeight", "6"),
        ("Scheduler.DistanceBeta", "0.005"), ("Scheduler.GraceSeconds", "60"), ("Import.MaxQuantityPerRow", "600"),
        ("Battery.TripPercentPerMeter", "0.15"), ("Battery.TripReservePercent", "15"),
        ("Scheduler.NormalDueMinutes", "180"), ("Scheduler.HighDueMinutes", "60"), ("Scheduler.UrgentDueMinutes", "15")
    ];
}
