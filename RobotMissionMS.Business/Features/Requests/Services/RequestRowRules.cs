using System.Globalization;
using System.Text.RegularExpressions;
using RobotMissionMS.Business.Common;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Requests.Services;

/// <summary>One row as typed, either in the single request form or in an Excel file.</summary>
public sealed record RequestRowInput(int RowNo, string RequestCode, string Department, string ItemCode, string Quantity, string Priority,
    string Deadline, string Note);

public enum RequestRowError
{
    ItemNotFound, MissionTypeNotBatch, MissionTypeInactive, DepartmentNotFound, NotDepartment, OtherFloor, NoPickup,
    QuantityInvalid, QuantityTooLarge, PriorityInvalid, DeadlineInvalid, DeadlinePassed, RequestCodeTooLong, NoteTooLong, TemplateExample, SpecimenNotToLab, UrgentReasonMissing
}

/// <summary>A checked row. What was recognised before the first error stays filled, so it can be shown next to the error.</summary>
public sealed record RequestRow(RequestRowInput Input)
{
    public CatalogItem? Item { get; init; }
    public CatalogLocation? Location { get; init; }
    /// <summary>The location once it is known to receive deliveries.</summary>
    public CatalogLocation? Department { get; init; }
    public CatalogLocation? Pickup { get; init; }
    public MissionPriority Priority { get; init; }
    public DateTime? DeadlineAt { get; init; }
    /// <summary>What the clock time of the appointment was understood as: "08:00" sent at 23:00 is tomorrow.</summary>
    public string? DeadlineText { get; init; }
    /// <summary>One part is one mission and one compartment.</summary>
    public IReadOnlyList<int> Parts { get; init; } = [];
    public RequestRowError? Error { get; init; }
    public bool IsValid => Error is null;
}

/// <summary>Rule C1. The rules and their order follow validate() of engine.js.</summary>
public static partial class RequestRowRules
{
    public const int MaxQuantityPerRow = 600;
    public const int MaxRequestCodeLength = 40;
    public const int MaxNoteLength = 500;
    /// <summary>Note of the example row in the Excel template. That row is never a real request, even when it is not deleted.</summary>
    public const string TemplateExampleNote = "Dòng ví dụ, xoá trước khi gửi";
    /// <summary>Specimens (pickup kind SPECIMEN) go only to the laboratory of the floor; its code ends with this, e.g. F2-LAB.</summary>
    public const string LaboratorySuffix = "-LAB";

    private static readonly IReadOnlyDictionary<string, string> Priorities = new Dictionary<string, string>
    {
        ["THƯỜNG"] = "NORMAL", ["THUONG"] = "NORMAL", ["KHẨN"] = "URGENT", ["KHAN"] = "URGENT",
        ["NORMAL"] = "NORMAL", ["URGENT"] = "URGENT"
    };

    public static RequestRowInput FromForm(string? department, string? itemCode, string? quantity, string? priority, string? deadline, string? note) =>
        new(1, string.Empty, ClientText.Clean(department), ClientText.Clean(itemCode).ToUpperInvariant(), ClientText.Clean(quantity),
            ClientText.Clean(priority) is { Length: > 0 } value ? value : "NORMAL", ClientText.Clean(deadline), ClientText.Clean(note));

    /// <summary>Cells in the order of the template: request code, department, item, quantity, priority, deadline, note.</summary>
    public static RequestRowInput FromCells(int rowNo, IReadOnlyList<string> cells)
    {
        var priority = ClientText.Clean(cells[4]);
        return new RequestRowInput(rowNo, ClientText.Clean(cells[0]), CodeIn(cells[1]), CodeIn(cells[2]).ToUpperInvariant(), ClientText.Clean(cells[3]),
            Priorities.GetValueOrDefault(priority.Normalize().ToUpperInvariant(), priority), ClientText.Clean(cells[5]), ClientText.Clean(cells[6]));
    }

    public static RequestRow Check(RequestRowInput input, RequestCatalogData catalog, string operatorFloor, DateTime nowUtc)
    {
        var row = new RequestRow(input)
        {
            Item = catalog.Items.FirstOrDefault(item => item.Code == input.ItemCode),
            Location = catalog.Locations.FirstOrDefault(location => location.Code == input.Department)
        };
        if (IsTemplateExample(input)) return row with { Error = RequestRowError.TemplateExample };
        if (row.Item is not { } item) return row with { Error = RequestRowError.ItemNotFound };
        if (item.Mode != MissionMode.Batch) return row with { Error = RequestRowError.MissionTypeNotBatch };
        if (!item.MissionTypeIsActive) return row with { Error = RequestRowError.MissionTypeInactive };
        if (row.Location is not { } location) return row with { Error = RequestRowError.DepartmentNotFound };
        if (location.Kind != LocationKind.Dept) return row with { Error = RequestRowError.NotDepartment };
        row = row with { Department = location, Pickup = FindPickup(catalog, item, location) };
        if (location.Floor != operatorFloor) return row with { Error = RequestRowError.OtherFloor };
        if (row.Pickup is null) return row with { Error = RequestRowError.NoPickup };
        if (item.PickupKind == LocationKind.Specimen && !location.Code.EndsWith(LaboratorySuffix, StringComparison.OrdinalIgnoreCase))
            return row with { Error = RequestRowError.SpecimenNotToLab };
        if (!TryParseQuantity(input.Quantity, out var quantity) || quantity < 1) return row with { Error = RequestRowError.QuantityInvalid };
        if (quantity > MaxQuantityPerRow) return row with { Error = RequestRowError.QuantityTooLarge };
        if (!TryParsePriority(input.Priority, out var priority)) return row with { Error = RequestRowError.PriorityInvalid };
        DateTime? deadlineAt = null;
        if (input.Deadline.Length > 0)
        {
            if (!VietnamTime.TryParseClock(input.Deadline, out var time)) return row with { Error = RequestRowError.DeadlineInvalid };
            deadlineAt = VietnamTime.NextDeadline(time, nowUtc);
            if (deadlineAt <= nowUtc) return row with { Error = RequestRowError.DeadlinePassed };
        }
        if (input.RequestCode.Length > MaxRequestCodeLength) return row with { Error = RequestRowError.RequestCodeTooLong };
        if (input.Note.Length > MaxNoteLength) return row with { Error = RequestRowError.NoteTooLong };
        // URGENT goes before everything else, so somebody has to answer for it: who asked for it and why.
        if (priority == MissionPriority.Urgent && input.Note.Length == 0) return row with { Error = RequestRowError.UrgentReasonMissing };
        return row with { Priority = priority, DeadlineAt = deadlineAt, DeadlineText = deadlineAt is { } at ? VietnamTime.Due(at, nowUtc) : null, Parts = Split((int)quantity, item.MaxQtyPerSlot) };
    }

    public static bool IsTemplateExample(RequestRowInput input) =>
        string.Equals(input.Note.Normalize(), TemplateExampleNote.Normalize(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Full compartments first, the remainder in the last one.</summary>
    public static IReadOnlyList<int> Split(int quantity, int capacity)
    {
        var parts = new List<int>();
        for (var left = quantity; left > 0; left -= capacity) parts.Add(Math.Min(capacity, left));
        return parts;
    }

    /// <summary>A whole number; text that is not a number is rejected.</summary>
    public static bool TryParseQuantity(string? text, out decimal quantity) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out quantity)
        && decimal.Truncate(quantity) == quantity;

    public static bool TryParsePriority(string? text, out MissionPriority priority)
    {
        (var known, priority) = text switch
        {
            "NORMAL" => (true, MissionPriority.Normal), "URGENT" => (true, MissionPriority.Urgent),
            _ => (false, MissionPriority.Normal)
        };
        return known;
    }

    private static CatalogLocation? FindPickup(RequestCatalogData catalog, CatalogItem item, CatalogLocation department)
    {
        if (item.PickupKind is not { } kind) return null;
        var configured = catalog.Pickups.FirstOrDefault(pickup => pickup.MissionTypeId == item.MissionTypeId && pickup.ZoneId == department.ZoneId);
        return catalog.Locations.FirstOrDefault(location => location.Id == configured?.LocationId && location.ZoneId == department.ZoneId)
            ?? catalog.Locations.FirstOrDefault(location => location.ZoneId == department.ZoneId && location.Kind == kind);
    }

    // "Khoa Nội A (F2-WARD-A)" or "F2-WARD-A · Khoa Nội A"
    private static string CodeIn(string? cell)
    {
        var text = ClientText.Clean(cell);
        var match = CodeInParentheses().Match(text);
        return match.Success ? match.Groups[1].Value : CodeSeparator().Split(text)[0].Trim();
    }

    [GeneratedRegex(@"\(([A-Z0-9-]+)\)\s*\z")]
    private static partial Regex CodeInParentheses();

    [GeneratedRegex(@"\s+[·|-]\s+")]
    private static partial Regex CodeSeparator();
}
