namespace RobotMissionMS.Business.Features.Maps.Services;

public enum MapError
{
    InvalidRequest, FloorNotFound, InvalidMap, VersionNotFound, VersionNotDraft, NodesInUse, WorldMismatch, EdgeNotFound
}

public sealed class MapResult<T> where T : class
{
    private MapResult(T? response, MapError? error, IReadOnlyList<string>? details) { Response = response; Error = error; Details = details ?? []; }
    public T? Response { get; }
    public MapError? Error { get; }

    /// <summary>D1 errors of the file, location codes that lose their node (D2), or nodes moved away from the Webots world.</summary>
    public IReadOnlyList<string> Details { get; }
    public bool IsSuccess => Error is null;
    public static MapResult<T> Success(T response) => new(response, null, null);
    public static MapResult<T> Failure(MapError error, IReadOnlyList<string>? details = null) => new(null, error, details);
}
