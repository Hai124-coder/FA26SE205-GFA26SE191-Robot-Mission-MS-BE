namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface IConfigurationRepository
{
    Task<IReadOnlyDictionary<string, string>> GetValuesAsync(IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken = default);
}
