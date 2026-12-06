namespace RobotMissionMS.DataAccess.Repositories.Interfaces;

public interface IRobotTypeRepository
{
    /// <summary>
    /// Returns all robot types in catalogue order.
    /// </summary>
    Task<IReadOnlyList<RobotTypeRow>> GetAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a single robot type by its TypeCode, or null if not found.
    /// </summary>
    Task<RobotTypeRow?> FindByTypeCodeAsync(string typeCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns false when active assigned work occupies a slot that would be
    /// removed by reducing this type's slot count.
    /// </summary>
    Task<bool> CanSetSlotsAsync(Guid id, int slots, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the editable fields of a robot type. Returns true if the row was found and updated.
    /// </summary>
    Task<bool> UpdateAsync(
        Guid id,
        Guid actorUserId,
        string name,
        int slots,
        string colorHex,
        string? description,
        int? slotLengthCm,
        int? slotWidthCm,
        int? slotHeightCm,
        decimal? maxLoadPerSlotKg,
        decimal? maxPayloadKg,
        decimal? speedMs,
        string? homeStationType,
        CancellationToken cancellationToken = default);
}

public sealed record RobotTypeRow(
    Guid    Id,
    string  TypeCode,
    string  Name,
    int     Slots,
    string  ColorHex,
    string? Description,
    int?    SlotLengthCm,
    int?    SlotWidthCm,
    int?    SlotHeightCm,
    decimal? MaxLoadPerSlotKg,
    decimal? MaxPayloadKg,
    decimal? SpeedMs,
    string? HomeStationType
)
{
    public string PayloadUnit { get; init; } = "kg";
    public string? HomeLabel { get; init; }
}
