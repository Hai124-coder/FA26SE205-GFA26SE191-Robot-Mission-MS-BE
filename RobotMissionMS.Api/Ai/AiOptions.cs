namespace RobotMissionMS.Api.Ai;

public sealed class AiOptions
{
    /// <summary>Address of the AI scheduler, for example http://127.0.0.1:8000. Empty: the AI is off and the fallback plans.</summary>
    public string? BaseUrl { get; init; }
    public double TimeoutSeconds { get; init; } = 5;
}
