using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using RobotMissionMS.Business.Features.Floors.DTOs;
using RobotMissionMS.Business.Features.Floors.Services;
using RobotMissionMS.Business.Features.Maps.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Maps.Services;

public sealed class MapService(IMapRepository repository, IDispatchSignal? dispatch = null) : IMapService
{
    public async Task<MapResult<MapImportResponse>> ImportDraftAsync(Guid userId, string floorCode, MapImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(floorCode)) return MapResult<MapImportResponse>.Failure(MapError.InvalidRequest);
        var floor = await repository.FindFloorAsync(floorCode.Trim(), cancellationToken);
        if (floor is null) return MapResult<MapImportResponse>.Failure(MapError.FloorNotFound);
        var validation = ValidatePackage(request, out var nodes, out var edges);
        if (validation.Count != 0) return MapResult<MapImportResponse>.Failure(MapError.InvalidMap, validation);

        var affectedLocationCodes = await repository.FindActiveLocationCodesWithoutNodesAsync(floor.Id,
            nodes.Select(node => node.Code).ToList(), cancellationToken);
        var current = await repository.GetPublishedShapeAsync(floor.Id, cancellationToken);
        var corridorY = request.CorridorY ?? current?.CorridorY;
        var background = string.IsNullOrWhiteSpace(request.BackgroundImagePath) ? current?.BackgroundImagePath : request.BackgroundImagePath.Trim();

        var sourceJson = JsonSerializer.Serialize(new
        {
            widthM = request.WidthM, heightM = request.HeightM, corridorY,
            nodes = nodes.Select(node => new { code = node.Code, nodeType = ToDatabaseName(node.NodeType), x = node.X, y = node.Y }),
            edges = edges.Select(edge => new { from = edge.FromCode, to = edge.ToCode, edge.DistanceMeters, bidirectional = edge.IsBidirectional })
        });
        var row = await repository.CreateDraftAsync(floor.Id, sourceJson, background, request.WidthM, request.HeightM, corridorY,
            nodes, edges, userId, DateTime.UtcNow, cancellationToken);
        var warnings = new List<string>();
        if (affectedLocationCodes.Count > 0)
            warnings.Add($"Bản nháp thiếu điểm của {affectedLocationCodes.Count} vị trí đang dùng ({string.Join(", ", affectedLocationCodes)}). Chưa phát hành được cho tới khi thêm lại các điểm này hoặc tắt các vị trí đó (D2).");
        var added = current is null ? [] : nodes.Where(node => !current.Nodes.ContainsKey(node.Code)).Select(node => node.Code).ToList();
        if (added.Count > 0)
            warnings.Add($"Có {added.Count} điểm mới chưa có trong world Webots ({string.Join(", ", added.Take(8))}{(added.Count > 8 ? ", …" : string.Empty)}). Robot đi thẳng giữa các điểm, hãy chắc đoạn đường mới không xuyên tường.");
        return MapResult<MapImportResponse>.Success(new MapImportResponse { MapVersion = ToResponse(row), Warnings = warnings,
            AffectedLocationCodes = affectedLocationCodes });
    }

    public async Task<MapResult<IReadOnlyList<MapVersionResponse>>> GetVersionsAsync(string floorCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(floorCode)) return MapResult<IReadOnlyList<MapVersionResponse>>.Failure(MapError.FloorNotFound);
        var floor = await repository.FindFloorAsync(floorCode.Trim(), cancellationToken);
        if (floor is null) return MapResult<IReadOnlyList<MapVersionResponse>>.Failure(MapError.FloorNotFound);
        var items = (await repository.GetVersionsAsync(floor.Id, cancellationToken)).Select(ToResponse).ToList();
        return MapResult<IReadOnlyList<MapVersionResponse>>.Success(items);
    }

    public async Task<MapResult<MapVersionResponse>> PublishAsync(Guid userId, string floorCode, int versionNo,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(floorCode) || versionNo <= 0)
            return MapResult<MapVersionResponse>.Failure(MapError.VersionNotFound);
        var floor = await repository.FindFloorAsync(floorCode.Trim(), cancellationToken);
        if (floor is null) return MapResult<MapVersionResponse>.Failure(MapError.FloorNotFound);
        var result = await repository.PublishAsync(floor.Id, versionNo, userId, DateTime.UtcNow, cancellationToken);
        return result.Kind switch
        {
            MapPublishDataKind.Success => MapResult<MapVersionResponse>.Success(ToResponse(result.Version!)),
            MapPublishDataKind.VersionNotFound => MapResult<MapVersionResponse>.Failure(MapError.VersionNotFound),
            MapPublishDataKind.VersionNotDraft => MapResult<MapVersionResponse>.Failure(MapError.VersionNotDraft),
            MapPublishDataKind.LocationsUseRemovedNodes => MapResult<MapVersionResponse>.Failure(MapError.NodesInUse, result.Details),
            MapPublishDataKind.WorldMismatch => MapResult<MapVersionResponse>.Failure(MapError.WorldMismatch, result.Details),
            MapPublishDataKind.MaintenanceRequired => MapResult<MapVersionResponse>.Failure(MapError.MaintenanceRequired, result.Details),
            MapPublishDataKind.TripsRunning => MapResult<MapVersionResponse>.Failure(MapError.TripsRunning, result.Details),
            _ => throw new InvalidOperationException("Map repository returned an invalid publish result.")
        };
    }

    /// <summary>D3: an edge of the published map is locked or opened again without a new file. Its code is "{from}~{to}".</summary>
    public async Task<MapResult<MapEdgeUpdateResponse>> UpdateEdgeAsync(Guid userId, string floorCode, string edgeCode, UpdateMapEdgeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var parts = (edgeCode ?? string.Empty).Split('~');
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(floorCode) || !Validator.TryValidateObject(request, new ValidationContext(request), null, true))
            return MapResult<MapEdgeUpdateResponse>.Failure(MapError.InvalidRequest);
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace)) return MapResult<MapEdgeUpdateResponse>.Failure(MapError.EdgeNotFound);
        var floor = await repository.FindFloorAsync(floorCode.Trim(), cancellationToken);
        if (floor is null) return MapResult<MapEdgeUpdateResponse>.Failure(MapError.FloorNotFound);
        var reason = request.Blocked ? (string.IsNullOrWhiteSpace(request.Reason) ? "Khoá tạm thời" : request.Reason.Trim()) : null;
        var result = await repository.UpdateEdgeAsync(floor.Id, parts[0], parts[1], request.Blocked, reason, userId, DateTime.UtcNow, cancellationToken);
        dispatch?.Wake(floor.Code); // other ways, other trips
        return result == MapEdgeUpdateData.Success
            ? MapResult<MapEdgeUpdateResponse>.Success(new MapEdgeUpdateResponse(MapEdgeResponse.CodeOf(parts[0], parts[1]), request.Blocked, reason))
            : MapResult<MapEdgeUpdateResponse>.Failure(MapError.EdgeNotFound);
    }

    /// <summary>D4: no new trip is sent; trips already running finish, new orders still join the queue.</summary>
    public async Task<MapResult<FloorMaintenanceResponse>> UpdateMaintenanceAsync(Guid userId, string floorCode,
        UpdateFloorMaintenanceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(floorCode)) return MapResult<FloorMaintenanceResponse>.Failure(MapError.FloorNotFound);
        var floor = await repository.FindFloorAsync(floorCode.Trim(), cancellationToken);
        if (floor is null) return MapResult<FloorMaintenanceResponse>.Failure(MapError.FloorNotFound);
        var result = await repository.UpdateMaintenanceAsync(floor.Id, request.Enabled, userId, DateTime.UtcNow, cancellationToken)
            ?? throw new InvalidOperationException("The floor disappeared after its maintenance update.");
        dispatch?.Wake(floor.Code); // orders that waited for the end of the maintenance leave at once
        return MapResult<FloorMaintenanceResponse>.Success(new FloorMaintenanceResponse { Floor = result.FloorCode,
            OperationMode = FloorService.ModeName(result.OperationMode), ActiveTripCount = result.ActiveTripCount });
    }

    /// <summary>D1 of docs/03: what is wrong in the file, one sentence per problem.</summary>
    private static List<string> ValidatePackage(MapImportRequest request, out IReadOnlyList<MapNodeCreateRow> nodes,
        out IReadOnlyList<MapEdgeCreateRow> edges)
    {
        var errors = new List<string>(); var parsedNodes = new List<MapNodeCreateRow>(); var parsedEdges = new List<MapEdgeCreateRow>();
        if (!Validator.TryValidateObject(request, new ValidationContext(request), null, true)) errors.Add("Kích thước tầng (widthM, heightM) hoặc dữ liệu chung không hợp lệ.");
        if (request.Nodes is not { Count: > 0 }) errors.Add("Bản đồ cần ít nhất một điểm.");
        if (request.Edges is not { Count: > 0 }) errors.Add("Bản đồ cần ít nhất một đoạn đường.");
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in request.Nodes ?? [])
        {
            if (node is null || !Validator.TryValidateObject(node, new ValidationContext(node), null, true)) { errors.Add("Có điểm thiếu mã hoặc loại."); continue; }
            var code = node.Code.Trim();
            if (!codes.Add(code)) { errors.Add($"Trùng mã điểm {code}."); continue; }
            if (!TryParseNodeType(node.NodeType, out var nodeType)) { errors.Add($"Loại của điểm {code} phải là WAYPOINT, STOP hoặc CHARGER."); continue; }
            if (node.X < 0 || node.X > request.WidthM || node.Y < 0 || node.Y > request.HeightM) { errors.Add($"Điểm {code} nằm ngoài tầng."); continue; }
            parsedNodes.Add(new MapNodeCreateRow(code, nodeType, node.X, node.Y));
        }
        var edgeKeys = new HashSet<string>(StringComparer.Ordinal);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in request.Edges ?? [])
        {
            if (edge is null || !Validator.TryValidateObject(edge, new ValidationContext(edge), null, true)) { errors.Add("Có đoạn đường thiếu điểm đầu, điểm cuối hoặc độ dài."); continue; }
            var from = edge.From.Trim(); var to = edge.To.Trim();
            if (from == to) { errors.Add($"Đoạn {from} → {to} nối một điểm với chính nó."); continue; }
            if (!codes.Contains(from) || !codes.Contains(to)) { errors.Add($"Đoạn {from} → {to} trỏ tới điểm không có."); continue; }
            var key = edge.IsBidirectional && string.CompareOrdinal(from, to) > 0 ? $"{to}|{from}|B" : $"{from}|{to}|{(edge.IsBidirectional ? "B" : "D")}";
            if (!edgeKeys.Add(key)) { errors.Add($"Trùng đoạn {from} → {to}."); continue; }
            parsedEdges.Add(new MapEdgeCreateRow(from, to, edge.DistanceMeters, edge.IsBidirectional));
            linked.Add(from); linked.Add(to);
        }
        if (parsedEdges.Count > 0)
            foreach (var node in parsedNodes.Where(node => !linked.Contains(node.Code))) errors.Add($"Điểm {node.Code} tách rời, không nối với đoạn đường nào.");
        nodes = parsedNodes; edges = parsedEdges; return errors;
    }

    private static bool TryParseNodeType(string value, out NodeType nodeType)
    {
        nodeType = value.Trim().ToUpperInvariant() switch { "WAYPOINT" => NodeType.Waypoint, "STOP" => NodeType.Stop, "CHARGER" => NodeType.Charger, _ => default };
        return value.Trim().ToUpperInvariant() is "WAYPOINT" or "STOP" or "CHARGER";
    }
    private static string ToDatabaseName(NodeType nodeType) => nodeType switch { NodeType.Waypoint => "WAYPOINT", NodeType.Stop => "STOP", NodeType.Charger => "CHARGER", _ => throw new ArgumentOutOfRangeException(nameof(nodeType)) };
    private static string StatusName(MapVersionStatus status) => status switch
    {
        MapVersionStatus.Draft => "DRAFT", MapVersionStatus.Published => "PUBLISHED", MapVersionStatus.Archived => "ARCHIVED",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
    private static MapVersionResponse ToResponse(MapVersionRow row) => new() { VersionNo = row.VersionNo,
        Status = StatusName(row.Status), WidthM = row.WidthM, HeightM = row.HeightM, ImportedAt = row.ImportedAt, ImportedBy = row.ImportedBy,
        PublishedAt = row.PublishedAt, NodeCount = row.NodeCount, EdgeCount = row.EdgeCount };
}
