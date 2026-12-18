using ClosedXML.Excel;
using RobotMissionMS.Business.Features.Requests.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Api.Imports;

/// <summary>Excel template with the same layout as the frontend mock.</summary>
public static class ImportTemplateBuilder
{
    private static readonly int[] Widths = [14, 16, 16, 10, 10, 10, 34];
    private const int LastInputRow = ExcelImportParser.MaximumRows + 1;

    public static byte[] Build(RequestCatalogData catalog)
    {
        using var workbook = new XLWorkbook();
        var requests = workbook.Worksheets.Add("YeuCau");
        requests.Cell(1, 1).InsertData(new[] { ExcelImportParser.Titles.ToArray() });
        requests.Cell(2, 1).InsertData(new[] { new object[] { "", "F2-ICU", "TH-NACL", 20, "Thường", "", RequestRowRules.TemplateExampleNote } });
        for (var column = 0; column < Widths.Length; column++) requests.Column(column + 1).Width = Widths[column];
        requests.Row(1).Style.Font.Bold = true;
        requests.SheetView.FreezeRows(1);

        var lists = workbook.Worksheets.Add("DanhMuc");
        var items = catalog.Items.Where(item => item.Mode == MissionMode.Batch && item.MissionTypeIsActive).ToList();
        var departments = catalog.Locations.Where(location => location.Kind == LocationKind.Dept).OrderBy(location => location.Floor).ToList();
        lists.Cell(1, 1).InsertData(new[] { new[] { "Mã hàng", "Tên hàng", "Loại việc", "Đơn vị", "Tối đa mỗi ngăn" } });
        lists.Cell(2, 1).InsertData(items.Select(item => new object[] { item.Code, item.Name, item.MissionTypeName, item.Unit, item.MaxQtyPerSlot }));
        var departmentHeader = items.Count + 3;
        lists.Cell(departmentHeader, 1).InsertData(new[] { new[] { "Mã khoa", "Tên khoa", "Tầng" } });
        lists.Cell(departmentHeader + 1, 1).InsertData(departments.Select(location => new object[] { location.Code, location.Name, location.Floor }));
        lists.Columns().AdjustToContents();

        if (departments.Count > 0)
            requests.Range(2, 2, LastInputRow, 2).CreateDataValidation().List(lists.Range(departmentHeader + 1, 1, departmentHeader + departments.Count, 1));
        if (items.Count > 0)
            requests.Range(2, 3, LastInputRow, 3).CreateDataValidation().List(lists.Range(2, 1, items.Count + 1, 1));
        requests.Range(2, 5, LastInputRow, 5).CreateDataValidation().List("\"Thường,Cao,Khẩn\"", true);

        workbook.Worksheets.Add("_RMMS").Cell(1, 1).Value = ExcelImportParser.CurrentTemplateVersion;
        workbook.Worksheet("_RMMS").Visibility = XLWorksheetVisibility.Hidden;
        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }
}
