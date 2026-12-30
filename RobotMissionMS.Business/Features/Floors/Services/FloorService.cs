using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using RobotMissionMS.Business.Common.DTOs;
using RobotMissionMS.Business.Features.Floors.DTOs;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Floors.Services;

public sealed partial class FloorService(IFloorRepository repository) : IFloorService
{
    /// <summary>An image of 2 MB is about 2.8 million characters once written as a data URL.</summary>
    public const int MaxBackgroundLength = 2 * 1024 * 1024 / 3 * 4 + 200;

    public async Task<FloorListResult> GetFloorsAsync(FloorListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!Validator.TryValidateObject(query, new ValidationContext(query), null, true)) return FloorListResult.Invalid();
        var rows = await repository.GetFloorsAsync(cancellationToken);
        var usage = await repository.GetUsageAsync(cancellationToken);
        var items = rows.Select(row => ToFloorResponse(row, usage.GetValueOrDefault(row.Id))).ToList();
        return FloorListResult.Success(new PagedResponse<FloorResponse> { Items = items.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToList(), Page = query.Page, PageSize = query.PageSize, Total = items.Count });
    }

    public async Task<FloorMapResult> GetPublishedMapAsync(string floorCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(floorCode))
            return FloorMapResult.Failure(FloorMapError.FloorNotFound);

        var floor = await repository.FindFloorByCodeAsync(floorCode.Trim(), cancellationToken);
        if (floor is not { IsActive: true })
            return FloorMapResult.Failure(FloorMapError.FloorNotFound);

        var map = await repository.GetPublishedMapAsync(floor.Id, cancellationToken);
        if (map is null)
            return FloorMapResult.Failure(FloorMapError.MapNotPublished);

        return FloorMapResult.Success(new FloorMapResponse
        {
            FloorCode = floor.Code,
            FloorName = floor.Name,
            VersionId = map.Id,
            VersionNo = map.VersionNo,
            BackgroundImagePath = map.BackgroundImagePath,
            WidthM = map.WidthM,
            HeightM = map.HeightM,
            CorridorY = map.CorridorY,
            Nodes = map.Nodes.Select(node => new MapNodeResponse
            {
                Id = node.Id,
                Code = node.Code,
                NodeType = NodeTypeName(node.NodeType),
                X = node.X,
                Y = node.Y
            }).ToList(),
            Edges = map.Edges.Select(edge => new MapEdgeResponse
            {
                Code = MapEdgeResponse.CodeOf(edge.FromCode, edge.ToCode),
                From = edge.FromCode,
                To = edge.ToCode,
                DistanceMeters = edge.DistanceMeters,
                IsBidirectional = edge.IsBidirectional,
                IsBlocked = edge.IsBlocked,
                BlockReason = edge.BlockReason
            }).ToList()
        });
    }

    /// <summary>saveFloor() of engine.js for a new floor, in its order of checks.</summary>
    public async Task<FloorWriteResult<CreatedFloorResponse>> CreateFloorAsync(Guid createdByUserId, CreateFloorRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (createdByUserId == Guid.Empty) return FloorWriteResult<CreatedFloorResponse>.Failure(FloorError.InvalidRequest);
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0) return FloorWriteResult<CreatedFloorResponse>.Failure(FloorError.NameRequired);
        if (name.Length > 200) return FloorWriteResult<CreatedFloorResponse>.Failure(FloorError.InvalidRequest);
        if (await repository.NameTakenAsync(name, null, cancellationToken)) return FloorWriteResult<CreatedFloorResponse>.Failure(FloorError.NameTaken);
        var code = request.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!FloorCode().IsMatch(code)) return FloorWriteResult<CreatedFloorResponse>.Failure(FloorError.CodeInvalid);
        if (await repository.FindFloorByCodeAsync(code, cancellationToken) is not null) return FloorWriteResult<CreatedFloorResponse>.Failure(FloorError.CodeTaken);
        FloorRow? source = null;
        if (!string.IsNullOrWhiteSpace(request.CopyFrom))
        {
            source = await repository.FindFloorByCodeAsync(request.CopyFrom.Trim(), cancellationToken);
            if (source is not { IsActive: true }) return FloorWriteResult<CreatedFloorResponse>.Failure(FloorError.CopySourceNotFound);
        }

        var (row, copied) = await repository.CreateFloorAsync(code, name, Clean(request.Description), source, createdByUserId, DateTime.UtcNow, cancellationToken);
        var usage = await repository.GetUsageAsync(cancellationToken);
        return FloorWriteResult<CreatedFloorResponse>.Success(new CreatedFloorResponse(ToFloorResponse(row, usage.GetValueOrDefault(row.Id)), copied));
    }

    public async Task<FloorWriteResult<UpdatedFloorResponse>> UpdateFloorAsync(Guid updatedByUserId, string floorCode, UpdateFloorRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (updatedByUserId == Guid.Empty || string.IsNullOrWhiteSpace(floorCode)) return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.InvalidRequest);
        var floor = await repository.FindFloorByCodeAsync(floorCode.Trim(), cancellationToken);
        if (floor is not { IsActive: true }) return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.NotFound);
        var name = request.Name is null ? floor.Name : request.Name.Trim();
        if (name.Length == 0) return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.NameRequired);
        if (name.Length > 200) return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.InvalidRequest);
        if (await repository.NameTakenAsync(name, floor.Id, cancellationToken)) return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.NameTaken);
        var background = request.Background?.Trim();
        if (!string.IsNullOrEmpty(background))
        {
            if (!background.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.BackgroundNotImage);
            if (background.Length > MaxBackgroundLength) return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.BackgroundTooLarge);
        }
        if (background is not null && !await repository.HasPublishedMapAsync(floor.Id, cancellationToken))
            return FloorWriteResult<UpdatedFloorResponse>.Failure(FloorError.MapNotPublished);

        var description = request.Description is null ? floor.Description : Clean(request.Description);
        var (row, changed) = await repository.UpdateFloorAsync(floor.Id, name, description, background, updatedByUserId, DateTime.UtcNow, cancellationToken);
        var usage = await repository.GetUsageAsync(cancellationToken);
        return FloorWriteResult<UpdatedFloorResponse>.Success(new UpdatedFloorResponse(ToFloorResponse(row, usage.GetValueOrDefault(row.Id)), changed));
    }

    /// <summary>floorDelAsk() and floorDelDo() of engine.js: blocked by the last floor, its robots and its open missions.</summary>
    public async Task<FloorWriteResult<FloorResponse>> DeleteFloorAsync(Guid deletedByUserId, string floorCode, CancellationToken cancellationToken = default)
    {
        if (deletedByUserId == Guid.Empty || string.IsNullOrWhiteSpace(floorCode)) return FloorWriteResult<FloorResponse>.Failure(FloorError.InvalidRequest);
        var floor = await repository.FindFloorByCodeAsync(floorCode.Trim(), cancellationToken);
        if (floor is not { IsActive: true }) return FloorWriteResult<FloorResponse>.Failure(FloorError.NotFound);
        var result = await repository.DeleteFloorAsync(floor.Id, deletedByUserId, DateTime.UtcNow, cancellationToken);
        if (result.Deleted) return FloorWriteResult<FloorResponse>.Success(ToFloorResponse(floor with { IsActive = false }, null));
        var blockers = new List<string>();
        if (result.OnlyFloor) blockers.Add("Đây là tầng duy nhất của bệnh viện");
        if (result.Robots > 0) blockers.Add($"Còn {result.Robots} robot gắn với tầng này. Ngừng dùng robot trước.");
        if (result.OpenTasks > 0) blockers.Add($"Còn {result.OpenTasks} nhiệm vụ chưa xong trên tầng này");
        return FloorWriteResult<FloorResponse>.Failure(FloorError.InUse, blockers);
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static FloorResponse ToFloorResponse(FloorRow row, FloorUsageRow? usage) => new()
    {
        Id = row.Id,
        Code = row.Code,
        Name = row.Name,
        Description = row.Description,
        IsActive = row.IsActive,
        // Asked for maintenance while trips ran (DRAINING): it is under maintenance once the last trip is over.
        OperationMode = row.OperationMode == ZoneMode.Draining && usage is { ActiveTrips: 0 } ? "MAINTENANCE" : ModeName(row.OperationMode),
        HasBackground = usage?.HasBackground ?? false,
        Usage = usage is null ? null : new FloorUsageResponse(usage.Locations, usage.Robots, usage.OpenTasks, usage.Schedules)
    };

    public static string ModeName(ZoneMode mode) => mode switch
    {
        ZoneMode.Normal => "NORMAL", ZoneMode.Draining => "DRAINING", ZoneMode.Maintenance => "MAINTENANCE",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static string NodeTypeName(NodeType type) => type switch
    {
        NodeType.Waypoint => "WAYPOINT", NodeType.Stop => "STOP", NodeType.Charger => "CHARGER", _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    [GeneratedRegex(@"\A[A-Z0-9_-]{1,8}\z")]
    private static partial Regex FloorCode();
}
