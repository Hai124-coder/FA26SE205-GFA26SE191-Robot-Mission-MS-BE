using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Binding;

/// <summary>
/// /robots/{id} takes the robot id or its code (MED-01). The frontend only knows codes (docs/02: public ids are codes).
/// An unknown code becomes Guid.Empty, so the action answers its usual 404.
/// </summary>
public sealed class RobotIdModelBinder : IModelBinder
{
    public async Task BindModelAsync(ModelBindingContext context)
    {
        var text = context.ValueProvider.GetValue(context.ModelName).FirstValue?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (Guid.TryParse(text, out var id))
        {
            context.Result = ModelBindingResult.Success(id);
            return;
        }
        var db = context.HttpContext.RequestServices.GetRequiredService<RobotMissionDbContext>();
        var found = await db.Robots.AsNoTracking().Where(robot => robot.RobotCode == text).Select(robot => (Guid?)robot.Id)
            .FirstOrDefaultAsync(context.HttpContext.RequestAborted);
        context.Result = ModelBindingResult.Success(found ?? Guid.Empty);
    }
}
