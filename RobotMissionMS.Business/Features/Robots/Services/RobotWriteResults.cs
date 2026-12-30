namespace RobotMissionMS.Business.Features.Robots.Services;

public enum RobotError
{
    InvalidRequest, NotFound, TypeNotFound, FloorNotFound, CodeInvalid, CodeTaken, CodeRetired, HomeInvalid, NoteTooLong, HasHistory, InUse,
    OpenIncident, AlreadySuspended, InMaintenanceSuspend, NotSuspended, Suspended, SuspendedBack, OnTrip, AlreadyInMaintenance,
    NotInMaintenance, Offline, Waiting, NotRetired, FloorRetired, NoHomeLeft,
    TypeNameRequired, TypeHomeRequired, TypeNameTaken, TypeSpeedInvalid, TypeSlotsInvalid, TypeSlotsInUse, TypePlanOverSlots,
    TypePayloadInvalid, TypeSlotKgInvalid, TypePayloadExceeded, TypeItemOverSlot
}

public sealed class RobotWriteResult<T> where T : class
{
    private RobotWriteResult(T? response, RobotError? error, IReadOnlyList<string>? args)
    { Response = response; Error = error; Args = args ?? []; }
    public T? Response { get; }
    public RobotError? Error { get; }

    /// <summary>Values that go into the sentence of the error: robot code, home label and floor, numbers of a robot type, blockers.</summary>
    public IReadOnlyList<string> Args { get; }
    public bool IsSuccess => Error is null;
    public static RobotWriteResult<T> Success(T response) => new(response, null, null);
    public static RobotWriteResult<T> Failure(RobotError error, params string[] args) => new(null, error, args);
}
