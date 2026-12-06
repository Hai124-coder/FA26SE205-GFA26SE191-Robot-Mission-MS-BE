namespace RobotMissionMS.Business.Features.Catalog.Services;

public enum CatalogError
{
    InvalidRequest,
    ItemNotFound, ItemCodeInvalid, ItemCodeTaken, ItemTypeInvalid, ItemNameRequired, ItemUnitRequired, ItemNameTaken, ItemKgInvalid, ItemCapInvalid, ItemOverSlot,
    TypeNotFound, TypeNameRequired, TypeNameTaken, TypeRobotRequired, TypeRobotInUse, TypePickupFloor, TypeTimeoutInvalid, TypeRobotNoSlots, TypeItemOverSlot,
    TypeActiveWork,
    ConfigRange, ConfigLevelsRange, ConfigLevelsOrder, ConfigWeightsRange, ConfigWeightsOrder, ConfigBetaRange
}

public sealed class CatalogWriteResult<T> where T : class
{
    private CatalogWriteResult(T? response, CatalogError? error, IReadOnlyList<string>? args)
    { Response = response; Error = error; Args = args ?? []; }
    public T? Response { get; }
    public CatalogError? Error { get; }

    /// <summary>Values that go into the sentence of the error: names, numbers, limits.</summary>
    public IReadOnlyList<string> Args { get; }
    public bool IsSuccess => Error is null;
    public static CatalogWriteResult<T> Success(T response) => new(response, null, null);
    public static CatalogWriteResult<T> Failure(CatalogError error, params string[] args) => new(null, error, args);
}
