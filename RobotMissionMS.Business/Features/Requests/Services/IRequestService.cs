namespace RobotMissionMS.Business.Features.Requests.Services;

public interface IRequestService
{
    Task<RequestRow> PreviewAsync(string floor, RequestRowInput input, CancellationToken cancellationToken = default);

    /// <summary>RequestCode is null when the row is not valid and nothing was created.</summary>
    Task<RequestCreateResult> CreateAsync(Guid userId, string floor, RequestRowInput input, CancellationToken cancellationToken = default);
}

public sealed record RequestCreateResult(RequestRow Row, string? RequestCode);
