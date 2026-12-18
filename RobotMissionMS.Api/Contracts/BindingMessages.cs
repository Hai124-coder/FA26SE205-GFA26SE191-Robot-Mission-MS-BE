using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;

namespace RobotMissionMS.Api.Contracts;

/// <summary>Sentences of ASP.NET model binding in Vietnamese, like every other error of the API.</summary>
public static partial class BindingMessages
{
    public static void UseVietnamese(DefaultModelBindingMessageProvider messages)
    {
        messages.SetAttemptedValueIsInvalidAccessor((value, field) => $"Giá trị '{value}' của {field} không hợp lệ");
        messages.SetNonPropertyAttemptedValueIsInvalidAccessor(value => $"Giá trị '{value}' không hợp lệ");
        messages.SetValueIsInvalidAccessor(value => $"Giá trị '{value}' không hợp lệ");
        messages.SetUnknownValueIsInvalidAccessor(field => $"Giá trị của {field} không hợp lệ");
        messages.SetNonPropertyUnknownValueIsInvalidAccessor(() => "Giá trị không hợp lệ");
        messages.SetValueMustNotBeNullAccessor(value => $"Giá trị '{value}' không được để trống");
        messages.SetValueMustBeANumberAccessor(field => $"{field} phải là số");
        messages.SetNonPropertyValueMustBeANumberAccessor(() => "Giá trị phải là số");
        messages.SetMissingBindRequiredValueAccessor(field => $"Thiếu giá trị của {field}");
        messages.SetMissingKeyOrValueAccessor(() => "Thiếu giá trị");
        messages.SetMissingRequestBodyRequiredValueAccessor(() => "Thiếu nội dung gửi lên");
    }

    /// <summary>Errors of the request. The JSON reader and the implicit [Required] still speak English, so their sentences are replaced here.</summary>
    public static Dictionary<string, string[]> Errors(ModelStateDictionary state) =>
        state.Where(entry => entry.Value is { Errors.Count: > 0 })
            .ToDictionary(entry => entry.Key, entry => entry.Value!.Errors.Select(Text).Distinct().ToArray());

    private static string Text(ModelError error)
    {
        var text = error.ErrorMessage ?? string.Empty;
        if (text.Length == 0) return "Giá trị không hợp lệ";
        if (text.StartsWith("The JSON value", StringComparison.Ordinal) || text.Contains("LineNumber:", StringComparison.Ordinal)) return "Sai kiểu dữ liệu hoặc JSON không đúng dạng";
        if (Required().Match(text) is { Success: true } required) return $"Thiếu {required.Groups[1].Value}";
        return text;
    }

    [GeneratedRegex(@"^The (.+) field is required\.$")]
    private static partial Regex Required();
}
