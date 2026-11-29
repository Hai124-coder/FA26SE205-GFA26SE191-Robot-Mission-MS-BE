namespace RobotMissionMS.Business.Features.Users.Services;

public enum DeleteUserError { InvalidRequest, UserNotFound, CannotDeleteSelf, LastActiveAdmin }

public sealed class DeleteUserResult
{
    private DeleteUserResult(DeleteUserError? error) => Error = error;
    public DeleteUserError? Error { get; }
    public bool IsSuccess => Error is null;
    public static DeleteUserResult Success() => new(null);
    public static DeleteUserResult Failure(DeleteUserError error) => new(error);
}
