using RobotMissionMS.DataAccess.Enums;
using static RobotMissionMS.DataAccess.Enums.MissionPriority;
using static RobotMissionMS.DataAccess.Enums.PasswordResetRequestStatus;

namespace RobotMissionMS.Seeder;

/// <summary>What goes wrong in one wave of the past two weeks, and how it ends.</summary>
internal enum HistoryStory
{
    None,
    /// <summary>B3: the robot clears an obstacle itself.</summary>
    Obstacle,
    /// <summary>B5: no connection for some seconds, or for minutes while the Operator waits.</summary>
    OfflineShort, OfflineLong,
    /// <summary>A5: the store loads too slowly; the Operator waits, or the store is done before the Operator answers.</summary>
    StoreSlow, StoreSlowAlone,
    /// <summary>A1: nobody takes the goods in time. Taken a little later; or brought back and delivered again; or brought back and cancelled.</summary>
    WardSlow, WardAwayAgain, WardAwayCancelled,
    /// <summary>B2: the robot breaks down with cargo, a person delivers it. BrokenLate: one appointment is missed by that.</summary>
    Broken, BrokenLate,
    /// <summary>B1: the robot breaks down before the pickup, the spare robot takes the trip.</summary>
    BrokenEarly,
    /// <summary>E3: the AI does not answer, the rules choose. The Operator notes it, or the next answer of the AI closes it.</summary>
    AiDown, AiDownAlone,
    /// <summary>Late without an incident: one supply too many for the only robot, a floor the Operator left paused too long, an appointment no robot can keep.</summary>
    TooManySupplies, PausedLong, TightDeadline
}

/// <summary>Fixed lists of the past two weeks: people, more items, what the departments ask for, the old timetable and forgotten passwords.</summary>
internal static class HistoryCatalog
{
    internal sealed record Person(string Username, string FullName, string Role, string? Floor, int Shift, bool Active = true);

    /// <summary>
    /// Shift 1 works from 06:00 to 14:00, shift 2 from 14:00 to 22:00, 0 has no shift. Only these people did the past work. Their passwords
    /// are random and known to nobody: to use an account, an Admin resets its password first.
    /// </summary>
    internal static readonly Person[] Staff =
    [
        new("ngan.vtt", "Võ Thị Thanh Ngân", "OPERATOR", "F2", 1), new("phuc.nh", "Nguyễn Hoàng Phúc", "OPERATOR", "F2", 1),
        new("thao.ltp", "Lê Thị Phương Thảo", "OPERATOR", "F2", 2), new("dat.tq", "Trần Quốc Đạt", "OPERATOR", "F2", 2),
        new("hanh.dtm", "Đặng Thị Mỹ Hạnh", "OPERATOR", "F3", 1), new("khang.bm", "Bùi Minh Khang", "OPERATOR", "F3", 1),
        new("yen.hth", "Huỳnh Thị Hải Yến", "OPERATOR", "F3", 2), new("loc.pv", "Phan Văn Lộc", "OPERATOR", "F3", 2),
        new("tu.ltc", "Lý Thị Cẩm Tú", "OPERATOR", "F2", 0),
        new("oanh.dtk", "Đoàn Thị Kim Oanh", "SUPERVISOR", null, 0), new("thinh.vd", "Vũ Đức Thịnh", "SUPERVISOR", null, 0),
        new(Admin, "Cao Thị Bích Vân", "ADMIN", null, 0),
        new("huy.ng", "Ngô Gia Huy", "OPERATOR", "F3", 0, false), new("ha.tt", "Tạ Thu Hà", "OPERATOR", "F2", 0, false),
        new("tuan.mt", "Mai Thanh Tuấn", "SUPERVISOR", null, 0, false)
    ];

    internal const string Admin = "van.ctb";
    /// <summary>The newest account: created, never used.</summary>
    internal const string Newcomer = "tu.ltc";

    internal static readonly ReferenceCatalog.ItemSpec[] Items =
    [
        new("TH-OMEP", "MEDICINE_DELIVERY", "Omeprazol 40 mg (tiêm)", "lọ", "lọ bột pha tiêm", 0.03m, 60, "Khay chia ô 60 lọ"),
        new("TH-FURO", "MEDICINE_DELIVERY", "Furosemid 20 mg/2 ml", "ống", "ống thuỷ tinh 2 ml", 0.01m, 50, "Khay chống sốc 50 ô"),
        new("TH-GLUC", "MEDICINE_DELIVERY", "Glucose 5% 500 ml", "chai", "chai nhựa 500 ml", 0.55m, 8, "Khối lượng (≤ 5 kg/ngăn)"),
        new("TH-ENOX", "MEDICINE_DELIVERY", "Enoxaparin 40 mg (tiêm)", "bơm", "bơm tiêm đóng sẵn 0,4 ml", 0.02m, 50, "Khay chia ô 50 bơm"),
        new("XN-DOM", "SPECIMEN_TRANSPORT", "Lọ mẫu đờm", "lọ", "lọ 50 ml có nắp", 0.05m, 20, "Giá đỡ 20 lỗ"),
        new("VT-DTRUYEN", "SUPPLY_DELIVERY", "Dây truyền dịch", "bộ", "bộ tiệt khuẩn đóng túi", 0.06m, 60, "Thể tích ngăn"),
        new("VT-KLUON", "SUPPLY_DELIVERY", "Kim luồn tĩnh mạch 22G", "hộp", "hộp 50 cái", 0.35m, 20, "Thể tích ngăn"),
        new("VT-SHTAY", "SUPPLY_DELIVERY", "Dung dịch sát khuẩn tay 500 ml", "chai", "chai 500 ml có vòi bơm", 0.55m, 16, "Thể tích ngăn")
    ];

    /// <summary>Who asked for an order that is usually not urgent, and why.</summary>
    internal static readonly string[] UrgentReasons = ["BS trực yêu cầu: bệnh nhân trở nặng", "Trưởng khoa yêu cầu: hết thuốc ở tủ trực", "Điều dưỡng trưởng yêu cầu: có ca mới nhập khoa"];

    /// <summary>What the departments of a floor ask for, with the usual amount and priority.</summary>
    internal sealed record Demand(string Floor, string Item, MissionPriority Priority, int Min, int Max, int Step, string[] Departments, string[] Notes);

    internal static readonly Demand[] Demands =
    [
        new("F2", "TH-NORA", Urgent, 10, 30, 5, ["ICU"], ["BS trực ICU yêu cầu: tụt huyết áp", "Điều dưỡng trưởng ICU yêu cầu: bổ sung xe cấp cứu"]),
        new("F2", "TH-CEFT", Normal, 10, 40, 10, ["SURG", "WARD-A", "PEDS"], ["Kháng sinh trước mổ", "Kháng sinh theo y lệnh"]),
        new("F2", "TH-PARA", Normal, 10, 40, 10, ["WARD-A", "WARD-B", "PEDS", "CARD", "SURG"], ["Giảm đau", "Hạ sốt", "Theo y lệnh"]),
        new("F2", "TH-AMOX", Normal, 10, 25, 5, ["PEDS", "RESP", "WARD-B"], ["Theo y lệnh", "Viêm hô hấp"]),
        new("F2", "TH-INSU", Normal, 5, 20, 5, ["WARD-A", "WARD-B", "CARD"], ["Insulin trước ăn", "Bổ sung tủ trực"]),
        new("F2", "TH-SALB", Normal, 5, 20, 5, ["RESP", "PEDS"], ["Thuốc khí dung"]),
        new("F2", "TH-NACL", Normal, 4, 12, 2, ["ICU", "SURG", "WARD-A", "WARD-B"], ["Dịch truyền"]),
        new("F2", "TH-OMEP", Normal, 10, 40, 10, ["ICU", "SURG", "WARD-B"], ["Dự phòng loét dạ dày"]),
        new("F2", "TH-FURO", Normal, 10, 30, 10, ["CARD", "ICU"], ["Suy tim, phù"]),
        new("F2", "TH-GLUC", Normal, 4, 8, 2, ["WARD-A", "ICU", "PEDS"], ["Dịch truyền"]),
        new("F2", "TH-ENOX", Normal, 5, 20, 5, ["CARD", "SURG"], ["Dự phòng huyết khối"]),
        new("F2", "VT-GANG-S", Normal, 5, 15, 5, ["PEDS", "WARD-A", "LAB"], [""]),
        new("F2", "VT-GANG-M", Normal, 5, 15, 5, ["ICU", "SURG", "WARD-B", "LAB"], [""]),
        new("F2", "VT-GAC", Normal, 20, 80, 20, ["SURG", "WARD-A", "RESP", "WARD-B"], ["Bổ sung tủ vật tư"]),
        new("F2", "VT-BOM5", Normal, 2, 8, 2, ["ICU", "PEDS", "LAB", "WARD-B"], [""]),
        new("F2", "VT-TBANG", Normal, 5, 20, 5, ["SURG", "WARD-A"], ["Thay băng sau mổ"]),
        new("F2", "VT-KTRANG", Normal, 6, 24, 6, ["RESP", "CARD", "PEDS"], [""]),
        new("F2", "VT-DTRUYEN", Normal, 20, 60, 10, ["ICU", "WARD-A", "PEDS", "CARD"], ["Bổ sung tủ vật tư"]),
        new("F2", "VT-KLUON", Normal, 4, 12, 2, ["ICU", "PEDS", "WARD-B"], ["Sắp hết kim luồn"]),
        new("F2", "VT-SHTAY", Normal, 4, 12, 4, ["WARD-A", "WARD-B", "ICU", "CARD"], [""]),
        new("F2", "XN-MAU", Normal, 10, 40, 5, ["LAB"], ["Mẫu sinh hoá buổi sáng", "Công thức máu"]),
        new("F2", "XN-KHIMAU", Urgent, 1, 4, 1, ["LAB"], ["BS trực ICU yêu cầu: khí máu động mạch"]),
        new("F2", "XN-NTIEU", Normal, 4, 16, 4, ["LAB"], ["Tổng phân tích nước tiểu"]),
        new("F2", "XN-DOM", Normal, 2, 8, 2, ["LAB"], ["Nuôi cấy đờm"]),
        new("F3", "TH-CEFT", Normal, 10, 40, 10, ["SURG-A", "SURG-B", "ORTHO"], ["Kháng sinh dự phòng", "Kháng sinh theo y lệnh"]),
        new("F3", "TH-PARA", Normal, 10, 30, 10, ["RECOV", "ORTHO", "OBS", "ENT", "SURG-A"], ["Giảm đau sau mổ", "Theo y lệnh"]),
        new("F3", "TH-NACL", Normal, 4, 12, 2, ["OBS", "RECOV", "OR", "SURG-B"], ["Dịch truyền"]),
        new("F3", "TH-SALB", Normal, 5, 15, 5, ["ENT"], ["Thuốc khí dung"]),
        new("F3", "TH-OMEP", Normal, 10, 30, 10, ["SURG-A", "ENDO", "RECOV"], ["Trước nội soi", "Dự phòng loét dạ dày"]),
        new("F3", "TH-ENOX", Normal, 5, 20, 5, ["ORTHO", "SURG-B"], ["Dự phòng huyết khối"]),
        new("F3", "TH-GLUC", Normal, 4, 8, 2, ["OBS", "RECOV"], ["Dịch truyền"]),
        new("F3", "TH-AMOX", Normal, 10, 25, 5, ["ENT", "OBS"], ["Theo y lệnh"]),
        new("F3", "TH-NORA", Urgent, 10, 20, 5, ["OR", "RECOV"], ["BS gây mê yêu cầu: tụt huyết áp"]),
        new("F3", "VT-GANG-S", Normal, 5, 15, 5, ["OBS", "ENT"], [""]),
        new("F3", "VT-GANG-M", Normal, 5, 15, 5, ["OR", "SURG-A", "ENDO", "SURG-B"], [""]),
        new("F3", "VT-GAC", Normal, 20, 80, 20, ["SURG-A", "SURG-B", "ORTHO", "OR"], ["Bổ sung tủ vật tư"]),
        new("F3", "VT-BOM5", Normal, 2, 8, 2, ["RECOV", "OBS"], [""]),
        new("F3", "VT-TBANG", Normal, 5, 20, 5, ["SURG-A", "ORTHO", "OR"], ["Bộ dụng cụ phẫu thuật", "Thay băng sau mổ"]),
        new("F3", "VT-KTRANG", Normal, 6, 24, 6, ["ENT", "XRAY", "ENDO"], [""]),
        new("F3", "VT-DTRUYEN", Normal, 20, 60, 10, ["RECOV", "OBS", "OR"], ["Bổ sung tủ vật tư"]),
        new("F3", "VT-KLUON", Normal, 4, 12, 2, ["RECOV", "OR"], ["Sắp hết kim luồn"]),
        new("F3", "VT-SHTAY", Normal, 4, 12, 4, ["XRAY", "ENDO", "ORTHO", "SURG-B"], [""])
    ];

    /// <summary>
    /// The timetable before LD-01 to LD-05. It is stored as deleted, so the page does not show it and the worker never runs it; it only owns
    /// the past rounds.
    /// </summary>
    internal static readonly (string Code, string Type, string Floor, string Time, int[] Days)[] Timetable =
    [
        ("LD-06", "WASTE_COLLECTION", "F2", "06:10", [1, 4]), ("LD-07", "WASTE_COLLECTION", "F2", "06:10", [2, 5]),
        ("LD-08", "WASTE_COLLECTION", "F2", "06:10", [3, 6]), ("LD-09", "WASTE_COLLECTION", "F2", "06:20", [7]),
        ("LD-10", "WASTE_COLLECTION", "F3", "06:40", [1, 4]), ("LD-11", "WASTE_COLLECTION", "F3", "06:40", [2, 5]),
        ("LD-12", "WASTE_COLLECTION", "F3", "06:40", [3, 6]), ("LD-13", "WASTE_COLLECTION", "F3", "06:50", [7]),
        ("LD-14", "CORRIDOR_CLEANING", "F2", "20:30", [1, 4]), ("LD-15", "CORRIDOR_CLEANING", "F2", "20:30", [2, 5]),
        ("LD-16", "CORRIDOR_CLEANING", "F2", "20:30", [3, 6]), ("LD-17", "CORRIDOR_CLEANING", "F2", "20:00", [7]),
        ("LD-18", "CORRIDOR_CLEANING", "F3", "21:00", [1, 3, 5]), ("LD-19", "CORRIDOR_CLEANING", "F3", "21:00", [2, 4, 6]),
        ("LD-20", "CORRIDOR_CLEANING", "F3", "20:30", [7])
    ];

    /// <summary>
    /// Forgotten passwords: who, how many days before the run, when, how it ended and after how many minutes. A rejected request belongs to
    /// a person who had left: the Admin locks the account at the same time.
    /// </summary>
    internal static readonly (string Username, int DaysAgo, string At, PasswordResetRequestStatus Result, int Minutes, string? Note)[] ForgottenPasswords =
    [
        ("phuc.nh", 58, "08:12", Done, 9, "Quên mật khẩu mới đặt"), ("yen.hth", 55, "14:05", Done, 14, null),
        ("oanh.dtk", 52, "09:31", Cancelled, 6, "Nhập sai nhiều lần"), ("khang.bm", 48, "10:20", Done, 22, "Nhầm mật khẩu với phần mềm khác"),
        ("tuan.mt", 45, "11:02", Done, 31, null), ("loc.pv", 43, "13:52", Done, 7, "Đang vào ca, cần gấp"),
        ("ngan.vtt", 40, "07:03", Done, 38, "Quên mật khẩu sau ngày nghỉ"), ("huy.ng", 37, "09:40", Rejected, 65, "Xin cấp lại để vào xem"),
        ("dat.tq", 34, "13:55", Cancelled, 4, null), ("thinh.vd", 31, "08:27", Done, 11, "Đổi máy tính, không nhớ mật khẩu"),
        ("hanh.dtm", 28, "07:21", Done, 25, null), ("thao.ltp", 25, "14:10", Done, 12, "Gõ sai do bật Caps Lock"),
        ("ha.tt", 23, "15:33", Rejected, 40, null), ("khang.bm", 20, "07:15", Done, 30, "Quên mật khẩu"),
        ("tuan.mt", 18, "10:26", Rejected, 55, "Xin cấp lại để xem báo cáo"), ("yen.hth", 15, "13:49", Done, 8, "Quên mật khẩu sau ngày nghỉ"),
        ("oanh.dtk", 11, "08:05", Done, 17, null), ("phuc.nh", 8, "07:40", Cancelled, 5, null),
        ("loc.pv", 5, "13:47", Done, 10, "Quên mật khẩu"), ("dat.tq", 2, "14:02", Done, 13, "Nhầm mật khẩu cũ")
    ];

    /// <summary>
    /// The waves of a day: an import file, or forms filled by hand. OnDay gets the number of the day (0 is 14 days ago, 13 is yesterday);
    /// without Weekend the wave is only there from Monday to Friday. A wave with a story always exists.
    /// </summary>
    internal sealed record Wave(char Slot, string Floor, string Time, bool File, int Medicines, int Supplies, int Specimens, Func<int, bool> OnDay, bool Weekend = false);

    internal static readonly Wave[] Waves =
    [
        new('A', "F2", "07:20", true, 6, 2, 0, _ => true, true), new('B', "F3", "08:10", true, 3, 2, 0, _ => true, true),
        new('C', "F2", "09:30", true, 0, 0, 4, day => day % 2 == 0), new('c', "F2", "09:30", false, 0, 0, 2, day => day % 2 == 1),
        new('D', "F3", "13:10", true, 3, 1, 0, day => day % 2 == 0), new('E', "F2", "14:00", true, 5, 2, 0, _ => true, true),
        new('d', "F3", "16:30", false, 1, 1, 0, day => day % 2 == 1), new('G', "F2", "19:00", false, 1, 0, 0, day => day % 3 == 0)
    ];

    /// <summary>Robot: the type of robot it happens to, by the first letters of its code.</summary>
    internal sealed record Story(int Day, char Slot, HistoryStory Kind, string Robot = "MED");

    internal static readonly Story[] Stories =
    [
        new(0, 'B', HistoryStory.OfflineLong), new(0, 'D', HistoryStory.TightDeadline), new(1, 'A', HistoryStory.WardSlow), new(1, 'D', HistoryStory.AiDown),
        new(2, 'A', HistoryStory.Obstacle), new(2, 'B', HistoryStory.OfflineShort, "SUP"), new(2, 'E', HistoryStory.TooManySupplies, "SUP"),
        new(3, 'E', HistoryStory.BrokenLate), new(4, 'A', HistoryStory.WardAwayAgain), new(5, 'B', HistoryStory.StoreSlow, "SUP"),
        new(5, 'C', HistoryStory.OfflineShort), new(5, 'E', HistoryStory.PausedLong), new(6, 'B', HistoryStory.TooManySupplies, "SUP"),
        new(6, 'C', HistoryStory.AiDown), new(6, 'G', HistoryStory.BrokenEarly), new(7, 'A', HistoryStory.OfflineLong), new(7, 'D', HistoryStory.TightDeadline),
        new(7, 'E', HistoryStory.WardAwayCancelled), new(8, 'A', HistoryStory.Obstacle, "SUP"), new(8, 'B', HistoryStory.BrokenLate, "SUP"),
        new(9, 'B', HistoryStory.OfflineLong), new(9, 'E', HistoryStory.TooManySupplies, "SUP"), new(10, 'D', HistoryStory.AiDownAlone),
        new(11, 'A', HistoryStory.StoreSlowAlone), new(11, 'B', HistoryStory.Broken), new(12, 'A', HistoryStory.PausedLong), new(12, 'B', HistoryStory.OfflineShort),
        new(12, 'D', HistoryStory.TightDeadline), new(12, 'E', HistoryStory.WardSlow), new(13, 'A', HistoryStory.Obstacle)
    ];

    /// <summary>E1: the waste robot of this floor is in maintenance when its round of this day starts.</summary>
    internal static readonly (int Day, string Floor)[] LateRounds = [(4, "F2"), (10, "F3")];
}
