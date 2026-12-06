using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Locations.DTOs;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Locations.Services;

public sealed partial class LocationService(ILocationRepository repository) : ILocationService
{
    /// <summary>A click on the floor plan takes the free stop of the published map within this many metres.</summary>
    public const double NodeRadiusM = 3;

    public async Task<LocationListResult> GetLocationsAsync(LocationListQuery query, string? operatorFloor,
        CancellationToken cancellationToken = default, bool withUsage = false)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, validateAllProperties: true))
            return LocationListResult.Failure(LocationListError.InvalidQuery);

        LocationKind? kind = null;
        if (!string.IsNullOrWhiteSpace(query.Kind))
        {
            if (!TryParseKind(query.Kind, out var parsedKind))
                return LocationListResult.Success(new PagedResponse<LocationResponse> { Items = [], Page = query.Page, PageSize = query.PageSize, Total = 0 });
            kind = parsedKind;
        }

        var floor = operatorFloor?.Trim() ?? query.Floor?.Trim();
        var rows = await repository.GetLocationsAsync(floor, kind, cancellationToken);
        var uses = withUsage
            ? await repository.GetUsesAsync(rows.Select(row => row.FloorId).Distinct().ToList(), cancellationToken)
            : null;
        var items = rows.Select(row => new LocationResponse
        {
            Id = row.Id, Code = row.Code, Name = row.Name, Description = row.Description, Floor = row.FloorCode, FloorName = row.FloorName,
            Kind = ToDatabaseName(row.Kind), MapNodeCode = row.MapNodeCode, IsRestrictedArea = row.IsRestrictedArea,
            RestrictedHours = row.RestrictedHours, IsActive = row.IsActive, RectX = row.RectX, RectY = row.RectY, RectW = row.RectW,
            RectH = row.RectH, Ports = row.Ports, Charging = row.Charging,
            UsedBy = uses is null ? null : uses.TryGetValue(row.Id, out var use) ? UsedBy(use) : [],
            Blockers = uses is null ? null : uses.TryGetValue(row.Id, out var used) ? Blockers(used) : []
        }).ToList();
        return LocationListResult.Success(new PagedResponse<LocationResponse>
        {
            Items = items.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToList(),
            Page = query.Page, PageSize = query.PageSize, Total = items.Count
        });
    }

    /// <summary>saveLoc() of engine.js for a new location, in its order of checks; the point clicked takes the nearest free stop.</summary>
    public async Task<LocationWriteResult<LocationResponse>> CreateLocationAsync(Guid createdByUserId, CreateLocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (createdByUserId == Guid.Empty || !IsValid(request)) return LocationWriteResult<LocationResponse>.Failure(LocationError.InvalidRequest);
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0) return LocationWriteResult<LocationResponse>.Failure(LocationError.NameRequired);
        if (name.Length > 200) return LocationWriteResult<LocationResponse>.Failure(LocationError.InvalidRequest);
        if (!TryParseKind(request.Kind, out var kind)) return LocationWriteResult<LocationResponse>.Failure(LocationError.KindInvalid);
        var code = request.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!LocationCode().IsMatch(code)) return LocationWriteResult<LocationResponse>.Failure(LocationError.CodeInvalid);
        if ((await repository.FindByCodeAsync(code, cancellationToken)).Count != 0) return LocationWriteResult<LocationResponse>.Failure(LocationError.CodeTaken);
        if (string.IsNullOrWhiteSpace(request.Floor)) return LocationWriteResult<LocationResponse>.Failure(LocationError.FloorNotFound);
        var floor = await repository.FindFloorAsync(request.Floor.Trim(), cancellationToken);
        if (floor is null) return LocationWriteResult<LocationResponse>.Failure(LocationError.FloorNotFound);
        if (!floor.IsActive) return LocationWriteResult<LocationResponse>.Failure(LocationError.FloorInactive);
        if (await repository.NameTakenAsync(floor.Id, name, null, cancellationToken)) return LocationWriteResult<LocationResponse>.Failure(LocationError.NameTaken);
        int? ports = null;
        if (IsChargingLocation(kind))
        {
            ports = request.Ports ?? 1;
            if (ports is < 1 or > 8) return LocationWriteResult<LocationResponse>.Failure(LocationError.PortsInvalid);
        }

        var node = await ResolveNodeAsync(floor.Id, request.MapNodeCode, request.X, request.Y, null, cancellationToken);
        if (node.Error is { } error) return LocationWriteResult<LocationResponse>.Failure(error);
        var row = await repository.CreateLocationAsync(new LocationCreateRow(code, name, Clean(request.Description), floor.Id, kind, node.Code!,
            request.IsRestrictedArea, Clean(request.RestrictedHours), ports), createdByUserId, DateTime.UtcNow, cancellationToken);
        return LocationWriteResult<LocationResponse>.Success(ToResponse(row));
    }

    /// <summary>saveLoc() of engine.js for an existing location; a room keeps its place, a point may move to another free stop.</summary>
    public async Task<LocationWriteResult<UpdatedLocationResponse>> UpdateLocationAsync(Guid updatedByUserId, string locationCode,
        UpdateLocationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (updatedByUserId == Guid.Empty || string.IsNullOrWhiteSpace(locationCode) || !IsValid(request))
            return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.InvalidRequest);
        var name = request.Name?.Trim();
        if (name is { Length: 0 }) return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.NameRequired);
        var matches = await repository.FindByCodeAsync(locationCode.Trim(), cancellationToken);
        if (matches.Count == 0) return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.NotFound);
        if (matches.Count > 1) return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.AmbiguousCode);
        var existing = matches[0];
        name ??= existing.Name;
        if (name.Length > 200) return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.InvalidRequest);
        if (request.Floor is not null && !string.Equals(existing.FloorCode, request.Floor.Trim(), StringComparison.Ordinal))
            return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.FloorChangeNotAllowed);
        if (await repository.NameTakenAsync(existing.FloorId, name, existing.Id, cancellationToken))
            return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.NameTaken);
        var kind = existing.Kind;
        if (request.Kind is not null && !TryParseKind(request.Kind, out kind))
            return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.KindInvalid);
        if (kind != existing.Kind)
        {
            var uses = await repository.GetUsesAsync([existing.FloorId], cancellationToken);
            if (uses.TryGetValue(existing.Id, out var use) && UsedBy(use) is { Count: > 0 } usedBy)
                return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.KindInUse, usedBy);
        }

        var nodeCode = existing.MapNodeCode;
        if (!existing.IsRoom && (request.MapNodeCode is not null || request.X is not null || request.Y is not null))
        {
            var node = await ResolveNodeAsync(existing.FloorId, request.MapNodeCode, request.X, request.Y, existing.Id, cancellationToken);
            if (node.Error is { } error) return LocationWriteResult<UpdatedLocationResponse>.Failure(error);
            nodeCode = node.Code!;
        }

        int? ports = null;
        if (IsChargingLocation(kind))
        {
            ports = request.Ports ?? existing.Ports ?? 1;
            if (ports is < 1 or > 8) return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.PortsInvalid);
            var busy = existing.Charging ?? 0;
            if (ports < busy) return LocationWriteResult<UpdatedLocationResponse>.Failure(LocationError.PortsBelowCharging, busy: busy);
        }

        var description = request.Description is null ? existing.Description : Clean(request.Description);
        var restricted = request.IsRestrictedArea ?? existing.IsRestrictedArea;
        var hours = request.RestrictedHours is null ? existing.RestrictedHours : Clean(request.RestrictedHours);
        if (name == existing.Name && kind == existing.Kind && nodeCode == existing.MapNodeCode && description == existing.Description
            && restricted == existing.IsRestrictedArea && hours == existing.RestrictedHours && (ports is null || ports == existing.Ports))
            return LocationWriteResult<UpdatedLocationResponse>.Success(new UpdatedLocationResponse(ToResponse(existing), false));

        var row = await repository.UpdateLocationAsync(existing.Id, new LocationUpdateRow(name, description, kind, nodeCode, restricted, hours, ports),
            updatedByUserId, DateTime.UtcNow, cancellationToken);
        return LocationWriteResult<UpdatedLocationResponse>.Success(new UpdatedLocationResponse(ToResponse(row), true));
    }

    public async Task<LocationWriteResult<LocationResponse>> UpdateLocationStatusAsync(Guid updatedByUserId, string locationCode,
        UpdateLocationStatusRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (updatedByUserId == Guid.Empty || string.IsNullOrWhiteSpace(locationCode) || !IsValid(request) || request.Active is null)
            return LocationWriteResult<LocationResponse>.Failure(LocationError.InvalidRequest);
        var matches = await repository.FindByCodeAsync(locationCode.Trim(), cancellationToken);
        if (matches.Count == 0) return LocationWriteResult<LocationResponse>.Failure(LocationError.NotFound);
        if (matches.Count > 1) return LocationWriteResult<LocationResponse>.Failure(LocationError.AmbiguousCode);
        var existing = matches[0];
        if (!request.Active.Value)
        {
            var usage = await repository.GetUsageAsync(existing.Id, cancellationToken);
            if (usage.PendingMissionCodes.Count != 0 || usage.ActiveScheduleNames.Count != 0 || usage.ActiveChargingSessions != 0)
                return LocationWriteResult<LocationResponse>.Failure(LocationError.InUse,
                    usage: new LocationUsage(usage.PendingMissionCodes, usage.ActiveScheduleNames, usage.ActiveChargingSessions));
        }

        var row = await repository.UpdateLocationStatusAsync(existing.Id, request.Active.Value, updatedByUserId, DateTime.UtcNow, cancellationToken);
        return LocationWriteResult<LocationResponse>.Success(ToResponse(row));
    }

    /// <summary>locDelAsk() and locDelDo() of engine.js.</summary>
    public async Task<LocationWriteResult<LocationResponse>> DeleteLocationAsync(Guid deletedByUserId, string locationCode,
        CancellationToken cancellationToken = default)
    {
        if (deletedByUserId == Guid.Empty || string.IsNullOrWhiteSpace(locationCode))
            return LocationWriteResult<LocationResponse>.Failure(LocationError.InvalidRequest);
        var matches = await repository.FindByCodeAsync(locationCode.Trim(), cancellationToken);
        if (matches.Count == 0) return LocationWriteResult<LocationResponse>.Failure(LocationError.NotFound);
        if (matches.Count > 1) return LocationWriteResult<LocationResponse>.Failure(LocationError.AmbiguousCode);
        var existing = matches[0];
        var uses = await repository.GetUsesAsync([existing.FloorId], cancellationToken);
        if (uses.TryGetValue(existing.Id, out var use) && Blockers(use) is { Count: > 0 } blockers)
            return LocationWriteResult<LocationResponse>.Failure(LocationError.InUse, blockers);
        await repository.DeleteLocationAsync(existing.Id, deletedByUserId, DateTime.UtcNow, cancellationToken);
        return LocationWriteResult<LocationResponse>.Success(ToResponse(existing with { IsActive = false }));
    }

    /// <summary>locUse() of engine.js.</summary>
    public static IReadOnlyList<string> UsedBy(LocationUseRow use)
    {
        var used = use.HomeOf.Select(robot => $"Trạm của {robot}").ToList();
        used.AddRange(use.PickupOf.Select(pickup => $"Điểm lấy: {pickup.Name}"));
        if (use.OpenMissionsTo > 0) used.Add($"{use.OpenMissionsTo} nhiệm vụ đang giao tới");
        return used;
    }

    /// <summary>locBlockers() of engine.js.</summary>
    public static IReadOnlyList<string> Blockers(LocationUseRow use)
    {
        var blockers = use.ChargingRobots.Select(robot => $"{robot} đang sạc tại đây").ToList();
        blockers.AddRange(use.HomeOf.Select(robot => $"là trạm của {robot}"));
        if (use.OpenMissionsTo > 0) blockers.Add($"{use.OpenMissionsTo} nhiệm vụ chưa xong tới điểm này");
        blockers.AddRange(use.UpcomingTrips.Select(trip => $"chuyến {trip} sắp đi qua"));
        blockers.AddRange(use.PickupOf.Where(pickup => pickup.Busy).Select(pickup => $"là điểm lấy của {pickup.Name} đang có nhiệm vụ"));
        return blockers;
    }

    /// <summary>X and Y are metres from the left and the top edge of the floor plan; the map keeps y growing to the north.</summary>
    private async Task<(string? Code, LocationError? Error)> ResolveNodeAsync(Guid floorId, string? mapNodeCode, double? x, double? y,
        Guid? exceptLocationId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(mapNodeCode))
            return await repository.PublishedMapContainsNodeAsync(floorId, mapNodeCode.Trim(), cancellationToken)
                ? (mapNodeCode.Trim(), null) : (null, LocationError.MapNodeNotFound);
        if (x is null || y is null) return (null, LocationError.InvalidRequest);
        if (await repository.PublishedMapHeightAsync(floorId, cancellationToken) is not { } height) return (null, LocationError.MapNotPublished);
        if (x < 0 || y < 0 || y > height) return (null, LocationError.InvalidRequest);
        var code = await repository.FindFreeNodeAsync(floorId, x.Value, height - y.Value, NodeRadiusM, exceptLocationId, cancellationToken);
        return code is null ? (null, LocationError.NoFreeNode) : (code, null);
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool TryParseKind(string? value, out LocationKind kind)
    {
        var name = value?.Trim().ToUpperInvariant();
        kind = name switch
        {
            "PHARMACY" => LocationKind.Pharmacy, "STORAGE" => LocationKind.Storage, "SPECIMEN" => LocationKind.Specimen,
            "DEPT" => LocationKind.Dept, "WASTE_STATION" => LocationKind.WasteStation, "WASTE_POINT" => LocationKind.WastePoint,
            "CHARGER" => LocationKind.Charger, "CLEAN_STATION" => LocationKind.CleanStation, "CORRIDOR" => LocationKind.Corridor,
            _ => default
        };
        return name is "PHARMACY" or "STORAGE" or "SPECIMEN" or "DEPT" or "WASTE_STATION" or "WASTE_POINT" or "CHARGER" or "CLEAN_STATION" or "CORRIDOR";
    }

    public static string ToDatabaseName(LocationKind kind) => kind switch
    {
        LocationKind.Pharmacy => "PHARMACY", LocationKind.Storage => "STORAGE", LocationKind.Specimen => "SPECIMEN", LocationKind.Dept => "DEPT",
        LocationKind.WasteStation => "WASTE_STATION", LocationKind.WastePoint => "WASTE_POINT", LocationKind.Charger => "CHARGER",
        LocationKind.CleanStation => "CLEAN_STATION", LocationKind.Corridor => "CORRIDOR",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown location kind.")
    };

    private static bool IsChargingLocation(LocationKind kind) => kind is LocationKind.Charger or LocationKind.CleanStation;

    private static bool IsValid(object request) => Validator.TryValidateObject(request, new ValidationContext(request), null, true);

    private static LocationResponse ToResponse(LocationManagementRow row) => new()
    {
        Id = row.Id, Code = row.Code, Name = row.Name, Description = row.Description, Floor = row.FloorCode,
        FloorName = row.FloorName, Kind = ToDatabaseName(row.Kind), MapNodeCode = row.MapNodeCode,
        IsRestrictedArea = row.IsRestrictedArea, RestrictedHours = row.RestrictedHours, IsActive = row.IsActive,
        Ports = row.Ports, Charging = row.Charging
    };

    [GeneratedRegex(@"\A[A-Z0-9_-]{2,24}\z")]
    private static partial Regex LocationCode();
}
