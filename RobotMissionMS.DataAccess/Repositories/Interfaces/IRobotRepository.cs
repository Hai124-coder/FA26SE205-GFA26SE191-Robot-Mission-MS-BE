using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface IRobotRepository
{
    /// <summary>
    /// Returns all robots matching the given filters, ordered by RobotCode.
    /// Pass floorCode to restrict to one zone (Operator sees only their floor).
    /// </summary>
    Task<IReadOnlyList<RobotListRow>> GetRobotsAsync(
        string?     floorCode,
        string?     typeCode,
        RobotState? state,
        bool?       isConnected,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns full detail for one robot including active trip stops and open alerts.
    /// Returns null when no robot with the given id exists.
    /// </summary>
    Task<RobotDetailRow?> GetRobotByIdAsync(Guid robotId, CancellationToken cancellationToken = default);

    Task<string?> FindRobotFloorAsync(Guid robotId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns trips, alerts and charging sessions for one robot within [fromUtc, toUtc].
    /// Returns null when no robot with the given id exists.
    /// </summary>
    Task<RobotHistoryData?> GetRobotHistoryAsync(
        Guid     robotId,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new robot. Returns the created row or an error code.
    /// </summary>
    Task<CreateRobotRepositoryResult> CreateRobotAsync(
        string  robotCode,
        Guid    robotTypeId,
        Guid    zoneId,
        Guid?   homeChargingStationId, Guid actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>Looks up a RobotType id by TypeCode. Returns null if not found.</summary>
    Task<Guid?> FindRobotTypeIdByCodeAsync(string typeCode, CancellationToken cancellationToken = default);

    /// <summary>Looks up a Zone id by Code. Returns null if not found.</summary>
    Task<Guid?> FindZoneIdByCodeAsync(string zoneCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates whether a station can be assigned as a robot's home station.
    /// A home station must be on the robot's zone, have an active location, be
    /// operational, and match the robot type's configured station type (when set).
    /// </summary>
    Task<HomeStationAssignmentError?> ValidateHomeChargingStationAsync(
        Guid robotTypeId,
        Guid zoneId,
        Guid stationId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the robot type and zone needed to validate a home-station update.</summary>
    Task<RobotHomeStationContext?> GetRobotHomeStationContextAsync(
        Guid robotId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates HomeChargingStationId of a robot. Returns the updated row or null if not found.
    /// </summary>
    Task<CreateRobotRow?> UpdateRobotAsync(
        Guid  robotId,
        Guid? homeChargingStationId, Guid actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes a robot by setting State = INACTIVE.
    /// Returns false when robot not found, throws when robot has an active trip.
    /// </summary>
    Task<DeleteRobotRepositoryResult> DeleteRobotAsync(
        Guid robotId, Guid actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a suspension request and lets existing work finish before entering INACTIVE.
    /// </summary>
    Task<SuspendRobotRepositoryResult> SuspendRobotAsync(
        Guid robotId, Guid actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes a suspended robot: sets State back to AVAILABLE.
    /// Requires an INACTIVE robot with a suspension marker and a live connection.
    /// </summary>
    Task<ResumeRobotRepositoryResult> ResumeRobotAsync(
        Guid robotId, Guid actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends an idle robot to charge: sets State = CHARGING.
    /// Only valid when State = AVAILABLE.
    /// </summary>
    Task<ChargeRobotRepositoryResult> ChargeRobotAsync(
        Guid robotId, Guid actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a robot into maintenance. Only valid when robot is not on an active trip.
    /// Sets State = MAINTENANCE.
    /// </summary>
    Task<MaintenanceRobotRepositoryResult> MaintenanceRobotAsync(
        Guid robotId, Guid actorUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a robot from maintenance to service: sets State = AVAILABLE.
    /// Only valid when State = MAINTENANCE.
    /// </summary>
    Task<BackToServiceRepositoryResult> BackToServiceAsync(
        Guid robotId, Guid actorUserId,
        CancellationToken cancellationToken = default);
}

public enum DeleteRobotRepositoryError { NotFound, OnActiveTrip }

public sealed class DeleteRobotRepositoryResult
{
    public bool IsSuccess { get; private init; }
    public DeleteRobotRepositoryError? Error { get; private init; }

    public static DeleteRobotRepositoryResult Success() => new() { IsSuccess = true };
    public static DeleteRobotRepositoryResult Failure(DeleteRobotRepositoryError e) =>
        new() { IsSuccess = false, Error = e };
}

public enum CreateRobotRepositoryError
{
    DuplicateCode,
}

public enum HomeStationAssignmentError
{
    NotFound,
    WrongZone,
    LocationInactive,
    StationOutOfService,
    IncompatibleType,
}

public sealed record RobotHomeStationContext(Guid RobotTypeId, Guid ZoneId);

public sealed class CreateRobotRepositoryResult
{
    public bool IsSuccess { get; private init; }
    public CreateRobotRow? Row { get; private init; }
    public CreateRobotRepositoryError? Error { get; private init; }

    public static CreateRobotRepositoryResult Success(CreateRobotRow row) =>
        new() { IsSuccess = true, Row = row };
    public static CreateRobotRepositoryResult Failure(CreateRobotRepositoryError error) =>
        new() { IsSuccess = false, Error = error };
}

public sealed record CreateRobotRow(
    Guid      Id,
    string    RobotCode,
    string    TypeCode,
    string    TypeName,
    string    FloorCode,
    string    FloorName,
    string    State,
    bool      IsConnected,
    int       Battery,
    string?   HomeStationCode,
    DateTime  CreatedAt
);

public sealed record RobotListRow(
    Guid      Id,
    string    RobotCode,
    string    TypeCode,
    string    TypeName,
    string    FloorCode,
    string    FloorName,
    RobotState State,
    bool      IsConnected,
    int       Battery,
    double?   CurrentX,
    double?   CurrentY,
    string?   ActiveTripCode,
    DateTime? LastHeartbeatAt,
    string?   HomeCode,
    string?   HomeName,
    int       Slots,
    bool      SuspendRequested,
    bool      AwaitingFirstConnection,
    string?   IncidentCode = null,
    string?   IncidentType = null,
    IncidentPhase? IncidentPhase = null,
    string?   Note = null,
    string?   NextStopName = null
);

public sealed record RobotDetailRow(
    Guid       Id,
    string     RobotCode,
    string     TypeCode,
    string     TypeName,
    int        Slots,
    string     FloorCode,
    string     FloorName,
    RobotState State,
    bool       IsConnected,
    int        Battery,
    double?    CurrentX,
    double?    CurrentY,
    DateTime?  LastHeartbeatAt,
    string?    HomeStationCode,
    IReadOnlyList<RobotMissionSlotRow>  MissionSlots,
    RobotActiveTripRow?                 ActiveTrip,
    IReadOnlyList<RobotAlertRow>        OpenAlerts
);

public sealed record RobotMissionSlotRow(
    int      SlotNo,
    string   MissionCode,
    string?  ItemCode,
    string?  ItemName,
    int?     Quantity,
    string?  ToLocationCode,
    string?  ToLocationName,
    string   MissionStatus
);

public sealed record RobotActiveTripRow(
    Guid     TripId,
    string   TripCode,
    TripStatus Status,
    DateTime?  StartedAt,
    IReadOnlyList<RobotTripStopRow> Stops
);

public sealed record RobotTripStopRow(
    int      Seq,
    string   LocationCode,
    string   LocationName,
    DateTime? ArrivedAt,
    DateTime? DepartedAt
);

public sealed record RobotAlertRow(
    Guid          AlertId,
    string        AlertType,
    AlertSeverity Severity,
    AlertCategory Category,
    string        Message,
    DateTime      CreatedAt
);

public sealed record RobotHistoryData(
    IReadOnlyList<RobotHistoryTripRow>            Trips,
    IReadOnlyList<RobotHistoryAlertRow>           Alerts,
    IReadOnlyList<RobotHistoryChargingSessionRow> ChargingSessions
);

public sealed record RobotHistoryTripRow(
    Guid       TripId,
    string     TripCode,
    TripStatus Status,
    int        MissionCount,
    DateTime?  StartedAt,
    DateTime?  CompletedAt,
    DateTime   CreatedAt
);

public sealed record RobotHistoryAlertRow(
    Guid          AlertId,
    string        AlertType,
    AlertSeverity Severity,
    AlertCategory Category,
    AlertStatus   Status,
    string        Message,
    DateTime      CreatedAt,
    DateTime?     ResolvedAt
);

public sealed record RobotHistoryChargingSessionRow(
    Guid     SessionId,
    string   StationName,
    string   StationLocationCode,
    DateTime QueuedAt,
    DateTime? StartedAt,
    DateTime? EndedAt
);

public enum SuspendRobotRepositoryError { NotFound, AlreadySuspended }

public sealed class SuspendRobotRepositoryResult
{
    public bool IsSuccess { get; private init; }
    public SuspendRobotRepositoryError? Error { get; private init; }
    public static SuspendRobotRepositoryResult Success() => new() { IsSuccess = true };
    public static SuspendRobotRepositoryResult Failure(SuspendRobotRepositoryError e) =>
        new() { IsSuccess = false, Error = e };
}

public enum ResumeRobotRepositoryError { NotFound, NotSuspended, Offline }

public sealed class ResumeRobotRepositoryResult
{
    public bool IsSuccess { get; private init; }
    public ResumeRobotRepositoryError? Error { get; private init; }
    public static ResumeRobotRepositoryResult Success() => new() { IsSuccess = true };
    public static ResumeRobotRepositoryResult Failure(ResumeRobotRepositoryError e) =>
        new() { IsSuccess = false, Error = e };
}

public enum ChargeRobotRepositoryError { NotFound, NotAvailable }

public sealed class ChargeRobotRepositoryResult
{
    public bool IsSuccess { get; private init; }
    public ChargeRobotRepositoryError? Error { get; private init; }
    public static ChargeRobotRepositoryResult Success() => new() { IsSuccess = true };
    public static ChargeRobotRepositoryResult Failure(ChargeRobotRepositoryError e) =>
        new() { IsSuccess = false, Error = e };
}

public enum MaintenanceRobotRepositoryError { NotFound, OnActiveTrip, AlreadyInMaintenance, Inactive }

public sealed class MaintenanceRobotRepositoryResult
{
    public bool IsSuccess { get; private init; }
    public MaintenanceRobotRepositoryError? Error { get; private init; }
    public static MaintenanceRobotRepositoryResult Success() => new() { IsSuccess = true };
    public static MaintenanceRobotRepositoryResult Failure(MaintenanceRobotRepositoryError e) =>
        new() { IsSuccess = false, Error = e };
}

public enum BackToServiceRepositoryError { NotFound, NotInMaintenance }

public sealed class BackToServiceRepositoryResult
{
    public bool IsSuccess { get; private init; }
    public BackToServiceRepositoryError? Error { get; private init; }
    public static BackToServiceRepositoryResult Success() => new() { IsSuccess = true };
    public static BackToServiceRepositoryResult Failure(BackToServiceRepositoryError e) =>
        new() { IsSuccess = false, Error = e };
}
