using RobotMissionMS.Business.Features.Floors.DTOs;

namespace RobotMissionMS.Business.Features.Floors.Services;

public enum FloorError
{
    InvalidRequest, NotFound, NameRequired, NameTaken, CodeInvalid, CodeTaken, CopySourceNotFound, MapNotPublished,
    BackgroundNotImage, BackgroundTooLarge, InUse
}

public sealed class FloorWriteResult<T> where T : class
{
    private FloorWriteResult(T? response, FloorError? error, IReadOnlyList<string>? blockers)
    { Response = response; Error = error; Blockers = blockers ?? []; }
    public T? Response { get; }
    public FloorError? Error { get; }

    /// <summary>Why a floor cannot be deleted, in the words of floorDelAsk() of engine.js.</summary>
    public IReadOnlyList<string> Blockers { get; }
    public bool IsSuccess => Error is null;
    public static FloorWriteResult<T> Success(T response) => new(response, null, null);
    public static FloorWriteResult<T> Failure(FloorError error, IReadOnlyList<string>? blockers = null) => new(null, error, blockers);
}
