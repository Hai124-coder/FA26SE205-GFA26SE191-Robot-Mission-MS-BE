namespace RobotMissionMS.Business.Features.Requests.Services;

public interface IRequestService
{
    Task<RequestRow> PreviewAsync(string floor, RequestRowInput input, CancellationToken cancellationToken = default);

    /// <summary>
    /// RequestCode is null when nothing was created: the row is not valid, or Similar tells which order it repeats.
    /// With a key, the same form sent again (double click, lost answer) gives the order it already made; another form with the same goods for the
    /// same department within two minutes is refused until the Operator confirms it. Without a key every call is a new order.
    /// </summary>
    Task<RequestCreateResult> CreateAsync(Guid userId, string floor, RequestRowInput input, string? idempotencyKey = null, bool confirmed = false,
        CancellationToken cancellationToken = default);
}

public sealed record RequestCreateResult(RequestRow Row, string? RequestCode, SimilarRequest? Similar = null);
public sealed record SimilarRequest(string RequestCode, DateTime CreatedAt);
