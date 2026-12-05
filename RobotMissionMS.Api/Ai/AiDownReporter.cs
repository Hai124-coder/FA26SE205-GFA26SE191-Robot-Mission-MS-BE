using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Plans.Services;

namespace RobotMissionMS.Api.Ai;

/// <summary>
/// Raises AI_DOWN through the incident service, which returns the open one instead of a second. The service is taken from the
/// scope when needed because it depends on the plan service itself.
/// </summary>
public sealed class AiDownReporter(IServiceProvider services) : IAiDownReporter
{
    public Task ReportAsync(CancellationToken cancellationToken = default) =>
        services.GetRequiredService<IIncidentCommandService>().RaiseAsync(new RaiseIncidentRequest { Type = "AI_DOWN" }, cancellationToken);

    public Task RecoveredAsync(CancellationToken cancellationToken = default) =>
        services.GetRequiredService<IIncidentCommandService>().AiRecoveredAsync(cancellationToken);
}
