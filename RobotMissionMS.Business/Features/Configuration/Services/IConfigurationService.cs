using RobotMissionMS.Business.Features.Configuration.DTOs;

namespace RobotMissionMS.Business.Features.Configuration.Services;

public interface IConfigurationService
{
    Task<ConfigurationResponse> GetAsync(CancellationToken cancellationToken = default);
}
