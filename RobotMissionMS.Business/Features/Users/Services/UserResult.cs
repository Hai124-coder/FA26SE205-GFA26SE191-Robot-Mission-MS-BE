namespace RobotMissionMS.Business.Features.Users.Services;

public enum UserError
{
    InvalidRequest,
    NotFound,
    NameRequired,
    RoleInvalid,
    SingleAdmin,
    UsernameInvalid,
    UsernameTaken,
    FloorRequired,
    SelfRole,
    ProtectedAdminRole,
    SelfLock,
    ProtectedAdminLock,
    ProtectedDelete,
    UseChangePassword
}

/// <summary>Expected outcome of a user administration action, independent of HTTP.</summary>
public sealed record UserResult<T>(T? Value, UserError? Error) where T : class
{
    public static implicit operator UserResult<T>(T value) => new(value, null);
    public static implicit operator UserResult<T>(UserError error) => new(null, error);
}
