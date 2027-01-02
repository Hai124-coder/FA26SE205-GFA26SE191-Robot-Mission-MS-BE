using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using Xunit;

namespace RobotMissionMS.Tests;

[Collection("api")]
public sealed class ImportTests(ApiFixture api)
{
    private static readonly string[] Vietnamese = ["Mã yêu cầu", "Khoa nhận", "Mã hàng", "Số lượng", "Ưu tiên", "Giờ hẹn", "Ghi chú"];
    private static readonly string[] English = ["request_code", "department", "item_code", "quantity", "priority", "deadline", "note"];
    private static readonly string[] Legacy = ["MaYeuCau", "Khoa", "MaHang", "SoLuong", "UuTien", "HanGiao", "GhiChu"];
    private static readonly XLCellValue[] Good = ["", "F2-ICU", "TH-NACL", 20, "Thường", "", ""];

    private static byte[] Book(string[] titles, IEnumerable<XLCellValue[]> rows, string? version = "RMMS-YC v3", int headerRow = 1, string sheetName = "YeuCau")
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add(sheetName);
        for (var column = 0; column < titles.Length; column++) sheet.Cell(headerRow, column + 1).Value = titles[column];
        var at = headerRow + 1;
        foreach (var row in rows)
        {
            for (var column = 0; column < row.Length; column++) sheet.Cell(at, column + 1).Value = row[column];
            at++;
        }
        if (version is not null) book.Worksheets.Add("_RMMS").Cell(1, 1).Value = version;
        using var output = new MemoryStream();
        book.SaveAs(output);
        return output.ToArray();
    }

    internal static byte[] Book(params XLCellValue[][] rows) => Book(Vietnamese, rows);

    private static byte[] Template() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Files", "mock-template.xlsx"));

    private Task<ApiClient> OperatorAsync() => api.LoginAsync("Operator1");
    private async Task<ApiReply> UploadAsync(byte[] content, string name = "yeu-cau.xlsx") => await (await OperatorAsync()).UploadAsync("/imports", content, name);
    private static string? Error(ApiReply draft, int row = 0) => draft.Body!["rows"]![row]!["error"]?.ToString();

    [Fact]
    public async Task Example_row_of_the_template_never_becomes_a_mission()
    {
        var draft = await UploadAsync(Template(), "RMMS_YeuCauGiaoHang_v4.xlsx");
        Assert.Equal(200, draft.Status);
        Assert.Matches("^DR-[0-9]+$", draft.Text("id"));
        Assert.Equal(("DRAFT", "", "RMMS_YeuCauGiaoHang_v4.xlsx"), (draft.Text("status")!, draft.Text("warning")!, draft.Text("fileName")!));
        var row = draft.Body!["rows"]!.AsArray().Single()!;
        Assert.Equal((2, "F2-ICU", "TH-NACL", "20", "Dòng ví dụ, xoá trước khi gửi"), ((int)row["row"]!, row["department"]!.ToString(), row["itemCode"]!.ToString(),
            row["quantity"]!.ToString(), row["note"]!.ToString()));
        Assert.Equal("Dòng ví dụ của file mẫu, không tạo nhiệm vụ (C1)", Error(draft));
        Assert.Equal((0, 1), ((int)draft.Body["summary"]!["valid"]!, (int)draft.Body["summary"]!["invalid"]!));
        (await (await OperatorAsync()).PostAsync($"/imports/{draft.Text("id")}/commit")).IsProblem(400, "IMPORT_NO_VALID_ROWS", "Không còn dòng hợp lệ");
    }

    [Fact]
    public async Task Rows_typed_under_a_forgotten_example_row_still_go_through()
    {
        var oper = await OperatorAsync();
        var example = new XLCellValue[] { "", "F2-ICU", "TH-NACL", 20, "Thường", "", "Dòng ví dụ, xoá trước khi gửi" };
        var draft = await oper.UploadAsync("/imports", Book(example, Good), "quen-xoa-dong-vi-du.xlsx");
        Assert.Equal("Dòng ví dụ của file mẫu, không tạo nhiệm vụ (C1)", Error(draft, 0));
        Assert.Null(Error(draft, 1));
        var commit = await oper.PostAsync($"/imports/{draft.Text("id")}/commit");
        Assert.Equal(200, commit.Status);
        Assert.Equal((1, 1, 3), ((int)commit.Body!["accepted"]!, (int)commit.Body["rejected"]!, (int)commit.Body["tasks"]!));
    }

    [Fact]
    public async Task Template_of_the_backend_has_the_layout_of_the_mock_and_its_example_row_is_flagged()
    {
        var content = await (await OperatorAsync()).DownloadAsync("/imports/template");
        using var mine = new XLWorkbook(new MemoryStream(content));
        using var mock = new XLWorkbook(new MemoryStream(Template()));
        Assert.Equal(mock.Worksheets.Select(sheet => sheet.Name), mine.Worksheets.Select(sheet => sheet.Name));
        foreach (var name in new[] { "YeuCau", "DanhMuc", "_RMMS" })
            foreach (var cell in mock.Worksheet(name).CellsUsed())
                Assert.Equal(cell.Value.ToString(), mine.Worksheet(name).Cell(cell.Address.RowNumber, cell.Address.ColumnNumber).Value.ToString());
        var uploaded = await UploadAsync(content);
        Assert.Equal((0, 1), ((int)uploaded.Body!["summary"]!["valid"]!, (int)uploaded.Body["summary"]!["invalid"]!));
        Assert.Equal("Dòng ví dụ của file mẫu, không tạo nhiệm vụ (C1)", Error(uploaded));
    }

    [Fact]
    public async Task First_backend_template_is_still_accepted()
    {
        using var book = new XLWorkbook(new MemoryStream(Book(Legacy, [Good], "templateVersion", headerRow: 4)));
        book.Worksheet("_RMMS").Cell(1, 2).Value = "RMMS-YC v4";
        using var output = new MemoryStream();
        book.SaveAs(output);
        var draft = await UploadAsync(output.ToArray());
        Assert.Equal(("", 5), (draft.Text("warning")!, (int)draft.Body!["rows"]![0]!["row"]!));
        Assert.Equal(1, (int)draft.Body["summary"]!["valid"]!);
    }

    [Fact]
    public async Task Other_titles_and_sheet_names()
    {
        Assert.Equal(1, (int)(await UploadAsync(Book(English, [Good]))).Body!["summary"]!["valid"]!);
        Assert.Equal(1, (int)(await UploadAsync(Book(Vietnamese, [Good], sheetName: "Yêu cầu"))).Body!["summary"]!["valid"]!);
        Assert.Equal(1, (int)(await UploadAsync(Book(Vietnamese, [Good], sheetName: "Sheet1"))).Body!["summary"]!["valid"]!);
        Assert.Equal("File không có dấu phiên bản mẫu RMMS (sheet _RMMS). Kiểm tra kỹ từng dòng.", (await UploadAsync(Book(Vietnamese, [Good], null))).Text("warning"));
        // The template before called the appointment "Hạn giao".
        var older = await UploadAsync(Book([.. Vietnamese.Select(title => title == "Giờ hẹn" ? "Hạn giao" : title)], [["YC-A", "F2-ICU", "TH-NACL", 1, "Thường", "23:58", ""]], "RMMS-YC v3"));
        Assert.Equal(("File dùng mẫu cũ (RMMS-YC v3), mẫu hiện tại là RMMS-YC v4. Danh mục có thể đã đổi.", "23:58"), (older.Text("warning"), older.Body!["rows"]![0]!["deadline"]!.ToString()));
    }

    [Fact]
    public async Task Files_that_cannot_be_used()
    {
        (await UploadAsync(Template(), "a.csv")).IsProblem(400, "IMPORT_NOT_XLSX",
            "RMMS chỉ nhận file Excel theo mẫu (.xlsx). “a.csv” không phải file mẫu. Hãy dùng file mẫu tải từ RMMS, điền rồi gửi lại.");
        (await UploadAsync([1, 2, 3])).IsProblem(400, "IMPORT_UNREADABLE", "Không đọc được file Excel này. File có thể bị hỏng hoặc có mật khẩu.");
        (await UploadAsync([])).IsProblem(400, "IMPORT_UNREADABLE");
        (await UploadAsync(Book(["A", "B"], []))).IsProblem(400, "IMPORT_NO_HEADER",
            "Không thấy dòng tiêu đề của mẫu trong sheet “YeuCau”. Cần các cột: Mã yêu cầu, Khoa nhận, Mã hàng, Số lượng, Ưu tiên, Giờ hẹn, Ghi chú.");
        (await UploadAsync(Book(["Mã hàng", "Khoa nhận"], []))).IsProblem(400, "IMPORT_MISSING_COLUMNS", "File thiếu cột: Số lượng, Ưu tiên. Hãy dùng đúng file mẫu.");
        (await UploadAsync(Book(Vietnamese, Enumerable.Repeat(Good, 601)))).IsProblem(400, "IMPORT_TOO_MANY_ROWS", "File có hơn 600 dòng. Hãy tách thành nhiều file.");
        (await UploadAsync(new byte[10 * 1024 * 1024 + 1])).IsProblem(413, "IMPORT_TOO_LARGE");
        (await (await OperatorAsync()).UploadAsync("/imports", [], null)).IsProblem(400, "IMPORT_NO_FILE", "Chưa chọn file");
    }

    [Fact]
    public async Task Rows_show_what_was_typed_and_why_it_is_refused()
    {
        var draft = await UploadAsync(Book(
            ["YC-1", "F2-ICU", "TH-NACL", 0, "Thường", "", ""],
            ["YC-2", "F2-ICU", "TH-NACL", "hai", "Thường", "", ""],
            ["YC-3", "F2-ICU", "TH-NACL", 601, "Thường", "", ""],
            ["YC-4", "F2-ICU", "TH-NACL", 1, "gấp", "", ""],
            ["YC-5", "F3-OBS", "TH-NACL", 1, "Thường", "", ""],
            ["YC-6", "F2-WARD-Z", "TH-NACL", 1, "Thường", "", ""],
            ["YC-7", "F2-ICU", "MAY-THO", 1, "Thường", "", ""],
            ["YC-8", "F2-ICU", "TH-NACL", 1, "Thường", "mai", ""],
            [new string('Y', 41), "F2-ICU", "TH-NACL", 1, "Thường", "", ""],
            [new string('Y', 300), new string('K', 300), new string('H', 300), new string('9', 300), new string('p', 300), new string('d', 300), new string('n', 3000)]));
        Assert.Equal(200, draft.Status);
        string[] expected = ["Số lượng phải là số nguyên lớn hơn 0 (C1)", "Số lượng phải là số nguyên lớn hơn 0 (C1)", "Số lượng tối đa 600 mỗi dòng, tách thành nhiều dòng",
            "Ưu tiên phải là Thường hoặc Khẩn", "Khoa Sản thuộc Tầng 3: Operator tầng 3 nhập dòng này", "Không có khoa “F2-WARD-Z” trên bản đồ (C1)",
            "“MAY-THO” không có trong danh mục hàng robot chở: không tạo nhiệm vụ, kho cho người vận chuyển (C3)", "Giờ hẹn phải có dạng HH:MM", "Mã yêu cầu tối đa 40 ký tự"];
        for (var row = 0; row < expected.Length; row++) Assert.Equal(expected[row], Error(draft, row));
        Assert.Equal(("0", "hai", "gấp"), (draft.Body!["rows"]![0]!["quantity"]!.ToString(), draft.Body["rows"]![1]!["quantity"]!.ToString(), draft.Body["rows"]![3]!["priority"]!.ToString()));
        Assert.Equal("""{"total":10,"valid":0,"invalid":10,"tasks":0,"requests":0,"imported":0,"newTasks":0}""", draft.Body["summary"]!.ToJsonString());

        var again = await (await OperatorAsync()).GetAsync($"/imports/{draft.Text("id")}");
        for (var row = 0; row < expected.Length; row++) Assert.Equal(expected[row], Error(again, row));
        (await (await OperatorAsync()).PostAsync($"/imports/{draft.Text("id")}/commit")).IsProblem(400, "IMPORT_NO_VALID_ROWS", "Không còn dòng hợp lệ");
    }

    [Fact]
    public async Task Cells_are_read_like_the_mock()
    {
        var oper = await OperatorAsync();
        var content = Book(
            ["", "Hồi sức tích cực (F2-ICU)", "TH-NACL · NaCl", 50, "thuong", 23.5 / 24, ""],
            ["", "F2-ICU", "th-para", "30", "KHẨN", "23:45", "BS trực"],
            ["", "F2-ICU", "TH-PARA", 30, "khan", new TimeSpan(23, 50, 0), "BS trực"],
            ["", "F2-ICU", "TH-PARA", 1.5, "Thường", "", ""]);
        api.Clock.SetLocal(10, 0);
        try
        {
            var rows = (await oper.UploadAsync("/imports", content)).Body!["rows"]!.AsArray();
            Assert.Equal(("F2-ICU", "TH-NACL", "NORMAL", "23:30", 7), (rows[0]!["department"]!.ToString(), rows[0]!["itemCode"]!.ToString(), rows[0]!["priority"]!.ToString(),
                rows[0]!["deadline"]!.ToString(), rows[0]!["parts"]!.AsArray().Count));
            Assert.Equal(("TH-PARA", "URGENT", "23:45"), (rows[1]!["itemCode"]!.ToString(), rows[1]!["priority"]!.ToString(), rows[1]!["deadline"]!.ToString()));
            Assert.Equal(("URGENT", "23:50"), (rows[2]!["priority"]!.ToString(), rows[2]!["deadline"]!.ToString()));
            Assert.Equal(("1.5", "Số lượng phải là số nguyên lớn hơn 0 (C1)"), (rows[3]!["quantity"]!.ToString(), rows[3]!["error"]!.ToString()));
        }
        finally { api.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Commit_creates_missions_of_the_valid_rows()
    {
        await api.ClearOperationsAsync();
        var oper = await OperatorAsync();
        var draft = await oper.UploadAsync("/imports", Book(
            ["YC-A", "F2-ICU", "TH-NACL", 20, "Thường", "", "một"], ["YC-A", "F2-PEDS", "TH-PARA", 45, "Thường", "", ""],
            ["", "F2-ICU", "TH-NORA", 5, "Khẩn", "", "BS trực"], ["", "F2-ICU", "TH-NORA", 6, "Khẩn", "", "BS trực"], ["YC-B", "F3-OBS", "TH-PARA", 1, "Thường", "", ""]), "dot-1.xlsx");
        Assert.Equal("""{"total":5,"valid":4,"invalid":1,"tasks":7,"requests":3,"imported":0,"newTasks":7}""", draft.Body!["summary"]!.ToJsonString());
        Assert.Empty((await oper.GetAsync("/imports")).Body!["items"]!.AsArray());

        var commit = await oper.PostAsync($"/imports/{draft.Text("id")}/commit");
        Assert.Equal(200, commit.Status);
        Assert.Matches("^NH-[0-9]+$", commit.Text("id"));
        Assert.Equal(("COMMITTED", "dot-1.xlsx", 4, 1, 7), (commit.Text("status")!, commit.Text("fileName")!, (int)commit.Body!["accepted"]!, (int)commit.Body["rejected"]!, (int)commit.Body["tasks"]!));
        var tasks = (await oper.GetAsync("/requests/YC-A")).Body!["tasks"]!.AsArray();
        Assert.Equal(["1/3", "2/3", "3/3", "1/2", "2/2"], tasks.Select(task => $"{task!["part"]}/{task["parts"]}"));
        Assert.Equal(["một", "một", "một", "", ""], tasks.Select(task => task!["userNote"]!.ToString()));
        Assert.Equal(3, await api.DbAsync(db => db.Requests.CountAsync()));
        Assert.Equal("Operator import dot-1.xlsx: 4 dòng hợp lệ → 7 nhiệm vụ", (await oper.GetAsync("/events")).Body!["items"]![0]!["text"]!.ToString());
        Assert.Equal(7, (int)(await oper.GetAsync("/tasks/queue")).Body!["pendingCount"]!);

        (await oper.GetAsync($"/imports/{draft.Text("id")}")).IsProblem(404, "IMPORT_NOT_FOUND", "Lô import này không còn (đã tạo nhiệm vụ hoặc đã bỏ)");
        (await oper.PostAsync($"/imports/{draft.Text("id")}/commit")).IsProblem(404, "IMPORT_NOT_FOUND");
        (await oper.PostAsync($"/imports/{commit.Text("id")}/commit")).IsProblem(404, "IMPORT_NOT_FOUND");
    }

    [Fact]
    public async Task Other_goods_under_the_same_request_code_in_a_later_file_join_the_request()
    {
        await api.ClearOperationsAsync();
        var oper = await OperatorAsync();
        foreach (var quantity in new[] { 5, 6 })
        {
            var draft = await oper.UploadAsync("/imports", Book(["YC-LAP", "F2-ICU", "TH-NORA", quantity, "Thường", "", ""]));
            Assert.Equal(0, (int)draft.Body!["summary"]!["imported"]!);
            Assert.Equal(200, (await oper.PostAsync($"/imports/{draft.Text("id")}/commit")).Status);
        }
        Assert.Equal(2, (await oper.GetAsync("/requests/YC-LAP")).Body!["tasks"]!.AsArray().Count);
        Assert.Equal(1, await api.DbAsync(db => db.Requests.CountAsync()));
    }

    [Fact]
    public async Task Imported_orders_leave_by_themselves_and_an_urgent_one_says_who_asked_for_it()
    {
        await api.ClearOperationsAsync();
        var oper = await OperatorAsync();
        var draft = await oper.UploadAsync("/imports", Book(["YC-GAP", "F2-PEDS", "TH-NORA", 5, "Khẩn", "", ""], ["YC-GAP", "F2-PEDS", "TH-NORA", 5, "Khẩn", "", "BS Lan: bé khó thở"],
            ["YC-CAO", "F2-PEDS", "TH-NORA", 5, "Cao", "", ""]));
        Assert.Equal(["Đơn Khẩn phải ghi ai yêu cầu và lý do ở ô Ghi chú", "", "Ưu tiên phải là Thường hoặc Khẩn"], draft.Body!["rows"]!.AsArray().Select(row => row!["error"]?.ToString() ?? ""));
        Assert.Equal(200, (await oper.PostAsync($"/imports/{draft.Text("id")}/commit")).Status);
        await api.DispatchAsync();
        Assert.Equal("ASSIGNED", (await oper.GetAsync("/requests/YC-GAP")).Body!["tasks"]!.AsArray().Single()!["status"]!.ToString());
    }

    [Fact]
    public async Task The_same_file_again_is_asked_about_and_creates_nothing_unseen()
    {
        await api.ClearOperationsAsync();
        var oper = await OperatorAsync();
        var file = Book(["YC-T2-1", "F2-ICU", "TH-NORA", 5, "Khẩn", "", "Hồi sức cần gấp"], ["", "F2-WARD-A", "TH-PARA", 20, "Thường", "", ""]);
        var first = await oper.UploadAsync("/imports", file, "dot-sang.xlsx");
        Assert.All(first.Body!["rows"]!.AsArray(), row => Assert.Null(row!["imported"]));
        Assert.Equal(200, (await oper.PostAsync($"/imports/{first.Text("id")}/commit")).Status);

        var again = await oper.UploadAsync("/imports", file, "dot-sang (1).xlsx");
        Assert.Equal((2, 2, 0), ((int)again.Body!["summary"]!["valid"]!, (int)again.Body["summary"]!["imported"]!, (int)again.Body["summary"]!["newTasks"]!));
        Assert.All(again.Body["rows"]!.AsArray(), row =>
        {
            Assert.True((bool)row!["valid"]!);
            Assert.Equal("dot-sang.xlsx", row["imported"]!["fileName"]!.ToString());
            Assert.Matches(@"^\d\d:\d\d ngày \d\d/\d\d$", row["imported"]!["at"]!.ToString());
        });
        // Nobody has said what to do, and there is nothing new to create.
        var commit = $"/imports/{again.Text("id")}/commit";
        (await oper.PostAsync(commit)).IsProblem(409, "IMPORT_DUPLICATE",
            "2 dòng giống hệt dòng đã nhập trước đó. Hãy chọn chỉ tạo dòng mới, hoặc tạo lại cả các dòng này nếu khoa cần thêm thật.");
        (await oper.PostAsync(commit, new { includeImported = false })).IsProblem(409, "IMPORT_DUPLICATE");
        Assert.Equal(2, await api.DbAsync(db => db.Missions.CountAsync()));
        Assert.Equal(again.Text("id"), (await oper.GetAsync($"/imports/{again.Text("id")}")).Text("id"));

        var forced = await oper.PostAsync(commit, new { includeImported = true });
        Assert.Equal((200, 2, 0, 0, 2), (forced.Status, (int)forced.Body!["accepted"]!, (int)forced.Body["skipped"]!, (int)forced.Body["rejected"]!, (int)forced.Body["tasks"]!));
        Assert.Equal(4, await api.DbAsync(db => db.Missions.CountAsync()));
    }

    [Fact]
    public async Task Rows_imported_before_can_be_left_out_while_the_new_ones_are_created()
    {
        await api.ClearOperationsAsync();
        var oper = await OperatorAsync();
        XLCellValue[] old = ["YC-1", "F2-ICU", "TH-NORA", 5, "Thường", "", ""];
        var first = await oper.UploadAsync("/imports", Book(old), "a.xlsx");
        Assert.Equal(200, (await oper.PostAsync($"/imports/{first.Text("id")}/commit")).Status);

        // The hospital corrected the priority and the note of the old row: still the same request.
        var second = await oper.UploadAsync("/imports", Book(["YC-1", "F2-ICU", "TH-NORA", 5, "Khẩn", "", "gấp"], ["YC-2", "F2-PEDS", "TH-PARA", 45, "Thường", "", ""],
            ["YC-3", "F2-WARD-Z", "TH-PARA", 5, "Thường", "", ""]), "b.xlsx");
        Assert.Equal("""{"total":3,"valid":2,"invalid":1,"tasks":3,"requests":2,"imported":1,"newTasks":2}""", second.Body!["summary"]!.ToJsonString());
        var commit = await oper.PostAsync($"/imports/{second.Text("id")}/commit", new { includeImported = false });
        Assert.Equal((200, 1, 1, 1, 2), (commit.Status, (int)commit.Body!["accepted"]!, (int)commit.Body["skipped"]!, (int)commit.Body["rejected"]!, (int)commit.Body["tasks"]!));
        Assert.Single((await oper.GetAsync("/requests/YC-1")).Body!["tasks"]!.AsArray());
        Assert.Equal("Operator import b.xlsx: 1 dòng hợp lệ → 2 nhiệm vụ, bỏ 1 dòng đã nhập trước đó", (await oper.GetAsync("/events")).Body!["items"]![0]!["text"]!.ToString());
        var history = (await oper.GetAsync("/imports")).Body!["items"]![0]!;
        Assert.Equal((3, 1, 2, 2), ((int)history["total"]!, (int)history["accepted"]!, (int)history["rejected"]!, (int)history["tasks"]!));

        // The row left out came from a.xlsx, not from b.xlsx.
        var third = await oper.UploadAsync("/imports", Book(old), "c.xlsx");
        Assert.Equal("a.xlsx", third.Body!["rows"]![0]!["imported"]!["fileName"]!.ToString());
    }

    [Fact]
    public async Task Rows_without_a_request_code_are_the_same_only_as_a_whole_and_within_the_shift()
    {
        await api.ClearOperationsAsync();
        var oper = await OperatorAsync();
        XLCellValue[] row = ["", "F2-ICU", "TH-NORA", 5, "Thường", "", "tủ trực"];
        async Task<bool> Asked(params XLCellValue[] cells) => (int)(await oper.UploadAsync("/imports", Book(cells))).Body!["summary"]!["imported"]! == 1;
        api.Clock.SetLocal(8, 0);
        try
        {
            var draft = await oper.UploadAsync("/imports", Book(row));
            Assert.Equal(200, (await oper.PostAsync($"/imports/{draft.Text("id")}/commit")).Status);
            Assert.True(await Asked(row));
            Assert.False(await Asked("", "F2-ICU", "TH-NORA", 6, "Thường", "", "tủ trực"));
            Assert.False(await Asked("", "F2-WARD-A", "TH-NORA", 5, "Thường", "", "tủ trực"));
            Assert.False(await Asked("", "F2-ICU", "TH-NORA", 5, "Thường", "", "giường 12"));
            Assert.False(await Asked("YC-9", "F2-ICU", "TH-NORA", 5, "Thường", "", "tủ trực"));
            // Tomorrow the same department needs the same goods again.
            api.Clock.Offset += TimeSpan.FromHours(12) + TimeSpan.FromMinutes(1);
            Assert.False(await Asked(row));
        }
        finally { api.Clock.Offset = TimeSpan.Zero; }

        // A cancelled order may come again.
        await api.ClearOperationsAsync();
        var wrong = await oper.UploadAsync("/imports", Book(row));
        Assert.Equal(200, (await oper.PostAsync($"/imports/{wrong.Text("id")}/commit")).Status);
        Assert.True(await Asked(row));
        var mission = await api.DbAsync(db => db.Missions.Select(value => value.MissionCode).SingleAsync());
        Assert.Equal(200, (await oper.PostAsync($"/tasks/{mission}/cancel", new { })).Status);
        Assert.False(await Asked(row));
    }

    [Fact]
    public async Task Generated_request_code_skips_codes_used_by_the_hospital()
    {
        await api.ClearOperationsAsync();
        var oper = await OperatorAsync();
        var next = await api.DbAsync(db => db.Database.SqlQuery<long>($"""SELECT last_value + 1 AS "Value" FROM public."RequestCode_seq" """).SingleAsync());
        var taken = $"YC-{next}";
        var draft = await oper.UploadAsync("/imports", Book([taken, "F2-ICU", "TH-NORA", 5, "Thường", "", ""], ["", "F2-ICU", "TH-NORA", 5, "Thường", "", ""]));
        Assert.Equal(200, (await oper.PostAsync($"/imports/{draft.Text("id")}/commit")).Status);
        Assert.Single((await oper.GetAsync($"/requests/{taken}")).Body!["tasks"]!.AsArray());
        Assert.Equal(2, await api.DbAsync(db => db.Requests.CountAsync()));
    }

    [Fact]
    public async Task A_deadline_that_passes_while_the_draft_is_open_is_refused()
    {
        var oper = await OperatorAsync();
        api.Clock.SetLocal(10, 0);
        try
        {
            var draft = await oper.UploadAsync("/imports", Book(["", "F2-ICU", "TH-NORA", 5, "Thường", "10:10", ""]));
            Assert.Null(Error(draft));
            api.Clock.SetLocal(10, 11);
            Assert.Equal("Giờ hẹn 10:10 đã qua (C1)", Error(await oper.GetAsync($"/imports/{draft.Text("id")}")));
            (await oper.PostAsync($"/imports/{draft.Text("id")}/commit")).IsProblem(400, "IMPORT_NO_VALID_ROWS");
        }
        finally { api.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Drafts_belong_to_their_author_and_floor()
    {
        var oper = await OperatorAsync();
        var id = (await oper.UploadAsync("/imports", Book(Good))).Text("id");
        var colleague = await api.LoginAsync(await api.AddOperatorAsync());
        var other = await api.LoginAsync("Operator2");
        (await colleague.PostAsync($"/imports/{id}/commit")).IsProblem(403, "IMPORT_FORBIDDEN");
        (await colleague.DeleteAsync($"/imports/{id}")).IsProblem(403, "IMPORT_FORBIDDEN");
        (await other.GetAsync($"/imports/{id}")).IsProblem(404, "IMPORT_NOT_FOUND");
        (await other.PostAsync($"/imports/{id}/commit")).IsProblem(404, "IMPORT_NOT_FOUND");
        Assert.Equal("""{"ok":true}""", (await oper.DeleteAsync($"/imports/{id}")).Body!.ToJsonString());
        Assert.Equal(200, (await oper.DeleteAsync($"/imports/{id}")).Status);
        (await oper.GetAsync($"/imports/{id}")).IsProblem(404, "IMPORT_NOT_FOUND");
    }

    [Fact]
    public async Task Unfinished_draft_comes_back_after_leaving_the_screen()
    {
        var oper = await OperatorAsync();
        var other = await api.LoginAsync("Operator2");
        // other tests of this class leave drafts of the same operator
        while ((await oper.GetAsync("/imports/current")).Body!["draft"]?["id"]?.ToString() is { } left) await oper.DeleteAsync($"/imports/{left}");
        var id = (await oper.UploadAsync("/imports", Book(Good))).Text("id");
        var current = (await oper.GetAsync("/imports/current")).Body!["draft"]!;
        Assert.Equal((id, "DRAFT"), (current["id"]!.ToString(), current["status"]!.ToString()));
        Assert.Null((await other.GetAsync("/imports/current")).Body!["draft"]);
        await oper.DeleteAsync($"/imports/{id}");
        Assert.Null((await oper.GetAsync("/imports/current")).Body!["draft"]);
    }

    [Fact]
    public async Task Hospital_file_is_marked_only_when_the_draft_is_committed()
    {
        await api.ClearOperationsAsync();
        var content = Book(Vietnamese, [["YC-H", "F2-ICU", "TH-NORA", 5, "Thường", "", ""]], null);
        await api.DbAsync(async db =>
        {
            db.HospitalFiles.Add(new HospitalFile { Id = Guid.NewGuid(), FileCode = "FILE-1", FileName = "bv.xlsx", SenderName = "Khoa Dược", Content = content,
                SizeBytes = content.Length, ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", RowCount = 1, ReceivedAt = DateTime.UtcNow.AddDays(-2) });
            await db.SaveChangesAsync();
        });
        var oper = await OperatorAsync();
        async Task<bool> Imported() => (bool)(await oper.GetAsync("/hospital-files")).Body!["items"]!.AsArray().Single()!["imported"]!;
        var file = (await oper.GetAsync("/hospital-files")).Body!["items"]![0]!;
        Assert.Equal(("FILE-1", "bv.xlsx", "Khoa Dược", 1), (file["id"]!.ToString(), file["fileName"]!.ToString(), file["from"]!.ToString(), (int)file["rows"]!));

        var first = await oper.PostAsync("/hospital-files/FILE-1/import");
        Assert.Equal((200, ""), (first.Status, first.Text("warning")));
        Assert.False(await Imported());
        var second = await oper.PostAsync("/hospital-files/FILE-1/import");
        Assert.Equal(200, second.Status);
        Assert.Equal(200, (await oper.PostAsync($"/imports/{first.Text("id")}/commit")).Status);
        (await oper.PostAsync($"/imports/{second.Text("id")}/commit")).IsProblem(409, "HOSPITAL_FILE_ALREADY_IMPORTED");
        (await oper.PostAsync("/hospital-files/FILE-1/import")).IsProblem(409, "HOSPITAL_FILE_ALREADY_IMPORTED");
        (await oper.PostAsync("/hospital-files/FILE-9/import")).IsProblem(404, "NOT_FOUND", "File này không còn trong hộp thư");
        Assert.Empty((await oper.GetAsync("/hospital-files")).Body!["items"]!.AsArray());
        Assert.Equal(1, await api.DbAsync(db => db.Missions.CountAsync()));
    }

    [Fact]
    public async Task A_hospital_file_is_shown_only_on_the_floors_it_has_rows_for()
    {
        await api.ClearOperationsAsync();
        var third = await api.DbAsync(db => db.Locations.Where(location => location.Zone.Code == "F3" && location.Kind == RobotMissionMS.DataAccess.Enums.LocationKind.Dept && location.IsActive).Select(location => location.Code).FirstAsync());
        var files = new Dictionary<string, byte[]>
        {
            ["chi tầng 2.xlsx"] = Book(["", "F2-ICU", "TH-NACL", 5, "Thường", "", ""]), ["chi tầng 3.xlsx"] = Book(["", third, "TH-NACL", 5, "Thường", "", ""]),
            ["hai tầng.xlsx"] = Book(["", "F2-ICU", "TH-NACL", 5, "Thường", "", ""], ["", third, "TH-NACL", 5, "Thường", "", ""]),
            ["không rõ khoa.xlsx"] = Book(["", "KHOA-LA", "TH-NACL", 5, "Thường", "", ""]), ["hỏng.xlsx"] = [1]
        };
        await api.DbAsync(async db =>
        {
            db.HospitalFiles.AddRange(files.Select(file => new HospitalFile { Id = Guid.NewGuid(), FileName = file.Key, SenderName = "Khoa Dược", Content = file.Value,
                SizeBytes = file.Value.Length, ContentType = "application/octet-stream", RowCount = 1, ReceivedAt = DateTime.UtcNow.AddMinutes(-1) }));
            await db.SaveChangesAsync();
        });
        async Task<List<string>> NamesAsync(string user) => (await (await api.LoginAsync(user)).GetAsync("/hospital-files")).Body!["items"]!.AsArray().Select(item => item!["fileName"]!.ToString()).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(files.Keys.Except(["chi tầng 3.xlsx"]).Order(StringComparer.Ordinal), await NamesAsync("Operator1"));
        Assert.Equal(files.Keys.Except(["chi tầng 2.xlsx"]).Order(StringComparer.Ordinal), await NamesAsync("Operator2"));
    }

    [Fact]
    public async Task Roles()
    {
        var sup = await api.LoginAsync("Supervisor1");
        (await sup.GetAsync("/hospital-files")).IsProblem(403, "FORBIDDEN");
        (await sup.UploadAsync("/imports", Template())).IsProblem(403, "FORBIDDEN");
        (await sup.GetAsync("/imports/template")).IsProblem(403, "FORBIDDEN");
        Assert.Equal(200, (await sup.GetAsync("/imports")).Status);
        (await (await OperatorAsync()).PostAsync("/imports/sample")).IsProblem(404, "NOT_FOUND");
    }

    [Fact]
    public void Resent_hospital_file_keeps_each_deadline_the_same_distance_after_arrival_and_gets_codes_of_its_own()
    {
        var old = Book(Legacy, [["YC-1", "F2-ICU", "TH-NACL", 20, "Thường", "09:52", ""], ["YC-2", "F2-ICU", "TH-NACL", 5, "Thường", "", ""], ["YC-3", "F2-ICU", "TH-NACL", 5, "Thường", "00:10", ""]]);
        var sent = new DateTimeOffset(2026, 12, 12, 9, 12, 0, TimeSpan.FromHours(7));
        var resent = new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.FromHours(7));

        using var book = new XLWorkbook(new MemoryStream(RobotMissionMS.Api.Development.DevelopmentScenarios.AsNewFile(old, sent, resent)));
        var sheet = book.Worksheet("YeuCau");
        Assert.Equal("15:40", sheet.Cell(2, 6).GetString()); // 40 phút sau lúc nhận, như file gốc
        Assert.Equal("", sheet.Cell(3, 6).GetString());      // không có hạn thì giữ trống
        Assert.Equal("05:58", sheet.Cell(4, 6).GetString()); // hạn qua nửa đêm của file gốc: 14 giờ 58 phút sau lúc nhận
        Assert.Equal("YC-1-1500", sheet.Cell(2, 1).GetString()); // mã cũ thì lúc import sẽ bị hỏi là đã nhập
        Assert.Equal("TH-NACL", sheet.Cell(2, 3).GetString());   // các cột khác không đổi
    }

    [Theory]
    [InlineData("23:50", "00:30", "2026-12-13 00:30")] // file gửi trước nửa đêm, hạn sau nửa đêm → ngày mai
    [InlineData("23:50", "17:00", "2026-12-12 17:00")] // trễ 6 tiếng → vẫn là hôm nay (đã qua)
    [InlineData("09:00", "10:30", "2026-12-12 10:30")]
    public void Clock_only_deadline_means_the_next_sensible_day(string now, string due, string expected)
    {
        var nowUtc = new DateTimeOffset(DateTime.Parse($"2026-12-12 {now}"), TimeSpan.FromHours(7)).UtcDateTime;
        var deadline = RobotMissionMS.Business.Common.VietnamTime.NextDeadline(TimeSpan.Parse(due), nowUtc);
        Assert.Equal(expected, RobotMissionMS.Business.Common.VietnamTime.Local(deadline).ToString("yyyy-MM-dd HH:mm"));
    }
}
