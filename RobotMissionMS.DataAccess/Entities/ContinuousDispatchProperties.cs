namespace RobotMissionMS.DataAccess.Entities;

// Columns of script 031 (continuous dispatch).
public partial class Zone
{
    /// <summary>Set: robots of the floor wait at their station until the Operator sends them.</summary>
    public DateTime? DispatchPausedAt { get; set; }
    public Guid? DispatchPausedByUserId { get; set; }
}

public partial class Mission
{
    /// <summary>Set: the Operator keeps the mission in the queue, no robot takes it.</summary>
    public DateTime? HeldAt { get; set; }
    /// <summary>The robot the Operator chose for this mission; cleared when it leaves.</summary>
    public Guid? PinnedRobotId { get; set; }
}

public partial class DispatchPlan
{
    /// <summary>Average time until the missions of the queue are delivered, as planned when the robot left.</summary>
    public int? AverageDeliverySec { get; set; }
    /// <summary>The same with first come, first served.</summary>
    public int? BaselineAverageDeliverySec { get; set; }
}
