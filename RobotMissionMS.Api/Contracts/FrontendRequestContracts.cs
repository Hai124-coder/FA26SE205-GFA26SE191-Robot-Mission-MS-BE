using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using RobotMissionMS.Business.Common;
using RobotMissionMS.Business.Features.Requests.Services;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Form of a single request. The quantity comes from a text box, so it may be a string, a number or empty.</summary>
public sealed record FrontendRequestForm(string? Department, string? ItemCode, JsonElement Quantity, string? Priority, string? Deadline, string? Note,
    bool? ConfirmDuplicate = null)
{
    public RequestRowInput ToInput() => RequestRowRules.FromForm(Department, ItemCode, FrontendJson.Text(Quantity), Priority, Deadline, Note);
}

public static class FrontendJson
{
    public static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };
}

/// <summary>rowDto of the frontend: preview of a single request and rows of an import.</summary>
public sealed record FrontendRequestRow(int Row, string? RequestCode, string Department, string? DepartmentName, string ItemCode, string? ItemName,
    string? Unit, string Quantity, string Priority, string? Deadline, string Note, string? MissionType, string? TypeName, string? Floor,
    string? PickupName, int? CapPerSlot, bool Valid, string? Error, IReadOnlyList<FrontendSplit>? Parts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FrontendImportedRow? Imported = null, string? DeadlineText = null);
/// <summary>The same row was imported before: at that time, from that file.</summary>
public sealed record FrontendImportedRow(string At, string FileName);
public sealed record FrontendSplit(int Quantity, decimal WeightKg);
public sealed record FrontendRequestDetail(string RequestCode, IReadOnlyList<FrontendTask> Tasks);

public static class FrontendRequestContractMapper
{
    public static FrontendRequestRow ToFrontend(this RequestRow row)
    {
        var input = row.Input;
        return new FrontendRequestRow(input.RowNo, NullIfEmpty(input.RequestCode), input.Department, row.Location?.Name, input.ItemCode, row.Item?.Name,
            row.Item?.Unit, input.Quantity, input.Priority, NullIfEmpty(input.Deadline), input.Note, row.Item?.MissionType, row.Item?.MissionTypeName,
            row.Department?.Floor, row.Pickup?.Name, row.Item?.MaxQtyPerSlot, row.IsValid, row.ErrorText(),
            row.IsValid ? row.Parts.Select(quantity => new FrontendSplit(quantity, quantity * row.Item!.KgPerUnit)).ToList() : null, DeadlineText: row.DeadlineText);
    }

    /// <summary>Same sentences as validate() of engine.js.</summary>
    public static string? ErrorText(this RequestRow row)
    {
        var input = row.Input;
        return row.Error switch
        {
            null => null,
            RequestRowError.ItemNotFound => $"“{OrBlank(input.ItemCode)}” không có trong danh mục hàng robot chở: không tạo nhiệm vụ, kho cho người vận chuyển (C3)",
            RequestRowError.MissionTypeNotBatch => "Loại việc của món hàng không hợp lệ",
            RequestRowError.MissionTypeInactive => $"Loại “{row.Item!.MissionTypeName}” đang tắt",
            RequestRowError.DepartmentNotFound => $"Không có khoa “{OrBlank(input.Department)}” trên bản đồ (C1)",
            RequestRowError.NotDepartment => $"“{row.Location!.Name}” không phải nơi nhận hàng (C1)",
            RequestRowError.OtherFloor => $"{row.Department!.Name} thuộc {ShortFloor(row)}: Operator {ShortFloor(row).ToLower(CultureInfo.InvariantCulture)} nhập dòng này",
            RequestRowError.NoPickup => $"Tầng {row.Department!.Floor} chưa có điểm lấy hàng cho “{row.Item!.MissionTypeName}” (BR-04)",
            RequestRowError.QuantityInvalid => "Số lượng phải là số nguyên lớn hơn 0 (C1)",
            RequestRowError.QuantityTooLarge => $"Số lượng tối đa {RequestRowRules.MaxQuantityPerRow} mỗi dòng, tách thành nhiều dòng",
            RequestRowError.PriorityInvalid => "Ưu tiên phải là Thường hoặc Khẩn",
            RequestRowError.DeadlineInvalid => "Giờ hẹn phải có dạng HH:MM",
            RequestRowError.DeadlinePassed => $"Giờ hẹn {input.Deadline} đã qua (C1)",
            RequestRowError.RequestCodeTooLong => $"Mã yêu cầu tối đa {RequestRowRules.MaxRequestCodeLength} ký tự",
            RequestRowError.NoteTooLong => $"Ghi chú tối đa {RequestRowRules.MaxNoteLength} ký tự",
            RequestRowError.UrgentReasonMissing => "Đơn Khẩn phải ghi ai yêu cầu và lý do ở ô Ghi chú",
            RequestRowError.TemplateExample => "Dòng ví dụ của file mẫu, không tạo nhiệm vụ (C1)",
            RequestRowError.SpecimenNotToLab => $"Mẫu xét nghiệm chỉ giao tới Phòng xét nghiệm, không giao tới {row.Location!.Name} (C1)",
            _ => throw new ArgumentOutOfRangeException(nameof(row))
        };
    }

    private static string ShortFloor(RequestRow row) => FrontendUserContractMapper.ShortFloorName(row.Department!.FloorName)!;
    private static string OrBlank(string text) => text.Length > 0 ? text : "(trống)";
    private static string? NullIfEmpty(string text) => text.Length > 0 ? text : null;
}
