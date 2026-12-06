using RobotMissionMS.Business.Features.Locations.DTOs;

namespace RobotMissionMS.Business.Features.Locations.Services;

public enum LocationError
{
    InvalidRequest, NotFound, AmbiguousCode, NameRequired, NameTaken, CodeInvalid, CodeTaken, KindInvalid, FloorNotFound, FloorInactive,
    FloorChangeNotAllowed, MapNotPublished, MapNodeNotFound, NoFreeNode, PortsInvalid, PortsBelowCharging, KindInUse, InUse
}

public sealed record LocationUsage(IReadOnlyList<string> PendingMissionCodes, IReadOnlyList<string> ActiveScheduleNames,
    int ActiveChargingSessions);

public sealed class LocationWriteResult<T> where T : class
{
    private LocationWriteResult(T? response, LocationError? error, IReadOnlyList<string>? details, int busy, LocationUsage? usage)
    { Response = response; Error = error; Details = details ?? []; Busy = busy; Usage = usage; }
    public T? Response { get; }
    public LocationError? Error { get; }

    /// <summary>KindInUse: locUse() of engine.js; InUse on delete: locBlockers() of engine.js.</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>PortsBelowCharging: robots charging at the station now.</summary>
    public int Busy { get; }

    /// <summary>InUse on a status change: what still needs the location.</summary>
    public LocationUsage? Usage { get; }
    public bool IsSuccess => Error is null;
    public static LocationWriteResult<T> Success(T response) => new(response, null, null, 0, null);
    public static LocationWriteResult<T> Failure(LocationError error, IReadOnlyList<string>? details = null, int busy = 0, LocationUsage? usage = null) =>
        new(null, error, details, busy, usage);
}
