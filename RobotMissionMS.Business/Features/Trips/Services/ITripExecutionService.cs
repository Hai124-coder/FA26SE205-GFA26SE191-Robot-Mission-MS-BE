namespace RobotMissionMS.Business.Features.Trips.Services;

public interface ITripExecutionService
{
    Task<TripExecutionResult> ApplyAsync(TripExecutionEvent input, CancellationToken cancellationToken = default);
}

/// <summary>ReturnSkipped: the robot went home without the RETURN stop (order sent by hand, older controller).</summary>
public enum TripExecutionEventType { Started, Arrived, PickupCompleted, CompartmentEmpty, DeliveryFailed, StopCompleted, Completed, ReturnSkipped }
public enum TripExecutionError { InvalidEvent, TripNotFound, RobotMismatch, StopNotFound, MissionNotFound, InvalidTransition, MissionNotCompleted }

/// <summary>ReportedStatus: with Completed, the status the robot reported at its station (CHARGING starts a charging session).</summary>
public sealed record TripExecutionEvent(Guid TripId, Guid RobotId, TripExecutionEventType Type, DateTimeOffset OccurredAt, int? StopSequence = null, Guid? MissionId = null,
    string? ReportedStatus = null);
public sealed class TripExecutionResult
{
    private TripExecutionResult(TripExecutionError? error) => Error = error;
    public TripExecutionError? Error { get; }
    public bool IsSuccess => Error is null;
    public static TripExecutionResult Success() => new(null);
    public static TripExecutionResult Failure(TripExecutionError error) => new(error);
}
