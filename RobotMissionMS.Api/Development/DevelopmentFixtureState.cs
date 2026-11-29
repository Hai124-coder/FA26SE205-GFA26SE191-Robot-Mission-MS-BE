namespace RobotMissionMS.Api.Development;

/// <summary>Volatile controls for local demonstrations. Never persisted or used by production workflows.</summary>
public sealed class DevelopmentFixtureState
{
    private readonly object gate = new();
    private State value = new(false, 1, false, false);

    public State Get()
    {
        lock (gate) return value;
    }

    public State Update(DevelopmentStatePatch patch)
    {
        lock (gate)
        {
            var speed = patch.Speed is { } requested && new[] { 1, 5, 10, 30, 60 }.Contains(requested) ? requested : value.Speed;
            value = new State(patch.Frozen ?? value.Frozen, speed, patch.AiDown ?? value.AiDown, patch.SimulateNoShow ?? value.SimulateNoShow);
            return value;
        }
    }

    public sealed record State(bool Frozen, int Speed, bool AiDown, bool SimulateNoShow);
}

public sealed class DevelopmentStatePatch
{
    public bool? Frozen { get; init; }
    public int? Speed { get; init; }
    public bool? AiDown { get; init; }
    public bool? SimulateNoShow { get; init; }
}
