using System.Globalization;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace RobotMissionMS.Api.Binding;

/// <summary>
/// Dates in the query string (from=2026-12-05) have no time zone. PostgreSQL "timestamp with time zone"
/// only takes UTC, so such dates are read as UTC instead of failing with a 500.
/// </summary>
public sealed class UtcDateTimeModelBinder : IModelBinder
{
    public Task BindModelAsync(ModelBindingContext context)
    {
        var value = context.ValueProvider.GetValue(context.ModelName);
        if (value == ValueProviderResult.None) return Task.CompletedTask;
        context.ModelState.SetModelValue(context.ModelName, value);
        var text = value.FirstValue;
        if (string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            context.Result = ModelBindingResult.Success(DateTime.SpecifyKind(at, DateTimeKind.Utc));
        else
            context.ModelState.TryAddModelError(context.ModelName, $"'{text}' is not a valid date.");
        return Task.CompletedTask;
    }
}

public sealed class UtcDateTimeModelBinderProvider : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context) =>
        // JSON bodies do not use model binders, so this only touches route and query values.
        context.Metadata.UnderlyingOrModelType == typeof(DateTime) ? new UtcDateTimeModelBinder() : null;
}
