using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Requests.Services;

namespace RobotMissionMS.Api.Imports;

public interface IExcelImportParser
{
    ExcelImportFile Parse(Stream content);
}

/// <summary>TemplateVersion is empty when the file has no _RMMS mark.</summary>
public sealed record ExcelImportFile(string TemplateVersion, IReadOnlyList<RequestRowInput> Rows);

/// <summary>Reads the template of the frontend (parseWorkbook in mocks/server/handlers/requests.js) and the first backend template.</summary>
public sealed partial class ExcelImportParser : IExcelImportParser
{
    public const string CurrentTemplateVersion = "RMMS-YC v4";
    public const int MaximumRows = 600;

    /// <summary>Older: the title of this column in the templates before.</summary>
    private sealed record Column(string Title, string English, string Legacy, bool Required, string? Older = null);

    private static readonly Column[] Columns =
    [
        new("Mã yêu cầu", "request_code", "MaYeuCau", false), new("Khoa nhận", "department", "Khoa", true),
        new("Mã hàng", "item_code", "MaHang", true), new("Số lượng", "quantity", "SoLuong", true),
        new("Ưu tiên", "priority", "UuTien", true), new("Giờ hẹn", "deadline", "HanGiao", false, "Hạn giao"),
        new("Ghi chú", "note", "GhiChu", false)
    ];
    private const int ItemColumn = 2;
    private const int DeadlineColumn = 5;

    public static IReadOnlyList<string> Titles { get; } = Columns.Select(column => column.Title).ToList();

    public ExcelImportFile Parse(Stream content)
    {
        XLWorkbook workbook;
        try { workbook = new XLWorkbook(content); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { throw new ImportException(FrontendProblems.ImportUnreadable); }
        using (workbook)
        {
            var sheet = workbook.Worksheets.FirstOrDefault(value => RequestSheetName().IsMatch(WithoutMarks(value.Name))) ?? workbook.Worksheets.First();
            var lines = sheet.RowsUsed(XLCellsUsedOptions.AllContents).ToList();
            var header = lines.FindIndex(line => line.CellsUsed().Any(cell => IsTitle(Text(cell), Columns[ItemColumn])));
            if (header < 0) throw new ImportException(FrontendProblems.ImportNoHeader(sheet.Name, Titles));

            var titles = lines[header].CellsUsed().Select(cell => (Text: Text(cell), cell.Address.ColumnNumber)).ToList();
            var positions = Columns.Select(column => titles.Where(title => IsTitle(title.Text, column)).Select(title => title.ColumnNumber).FirstOrDefault()).ToArray();
            var missing = Columns.Where((column, index) => column.Required && positions[index] == 0).Select(column => column.Title).ToList();
            if (missing.Count > 0) throw new ImportException(FrontendProblems.ImportMissingColumns(missing));

            var rows = new List<RequestRowInput>();
            foreach (var line in lines.Skip(header + 1))
            {
                var cells = positions.Select((position, index) => position == 0 ? string.Empty
                    : index == DeadlineColumn ? DeadlineText(line.Cell(position)) : Text(line.Cell(position))).ToList();
                if (line.CellsUsed().All(cell => Text(cell).Length == 0)) continue;
                rows.Add(RequestRowRules.FromCells(line.RowNumber(), cells));
                if (rows.Count > MaximumRows) throw new ImportException(FrontendProblems.ImportTooManyRows(MaximumRows));
            }
            return new ExcelImportFile(TemplateVersion(workbook), rows);
        }
    }

    // The frontend template keeps the version in A1; the first backend template had a key in A1 and the version in B1.
    private static string TemplateVersion(XLWorkbook workbook)
    {
        var mark = workbook.Worksheets.FirstOrDefault(value => value.Name == "_RMMS");
        if (mark is null) return string.Empty;
        var first = Text(mark.Cell(1, 1));
        return first == "templateVersion" ? Text(mark.Cell(1, 2)) : first;
    }

    private static bool IsTitle(string text, Column column) =>
        new[] { column.Title, column.English, column.Legacy, column.Older }.Any(title => string.Equals(title, text.Normalize(), StringComparison.OrdinalIgnoreCase));

    private static string Text(IXLCell cell)
    {
        var value = Value(cell);
        return value.Type switch
        {
            XLDataType.Number => value.GetNumber().ToString("R", CultureInfo.InvariantCulture),
            XLDataType.Error or XLDataType.Blank => string.Empty,
            _ => ClientText.Clean(value.ToString(CultureInfo.InvariantCulture))
        };
    }

    // Excel stores a time as a fraction of a day.
    private static string DeadlineText(IXLCell cell)
    {
        var value = Value(cell);
        return value.Type switch
        {
            XLDataType.Number when value.GetNumber() is >= 0 and < 1 => Clock(TimeSpan.FromDays(value.GetNumber())),
            XLDataType.TimeSpan => Clock(value.GetTimeSpan()),
            XLDataType.DateTime => Clock(value.GetDateTime().TimeOfDay),
            _ => Text(cell)
        };
    }

    private static string Clock(TimeSpan time) => TimeSpan.FromSeconds(Math.Round(time.TotalSeconds)).ToString(@"hh\:mm");

    private static XLCellValue Value(IXLCell cell) => cell.HasFormula ? cell.CachedValue : cell.Value;

    private static string WithoutMarks(string text) => string.Concat(text.Normalize(NormalizationForm.FormD)
        .Where(letter => CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark));

    [GeneratedRegex(@"\Ayeu ?cau\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequestSheetName();
}
