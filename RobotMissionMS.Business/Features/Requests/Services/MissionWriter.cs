using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Requests.Services;

/// <summary>Turns checked rows into requests and missions. The caller saves the changes.</summary>
public sealed class MissionWriter(RobotMissionDbContext db, IRequestCatalogRepository codes)
{
    public async Task<IReadOnlyList<Mission>> AddAsync(IReadOnlyList<RequestRow> rows, Batch batch, Guid userId, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var requests = await LoadRequestsAsync(rows, cancellationToken);
        var newCodes = new Queue<string>(await NewRequestCodesAsync(rows.Count(row => row.Input.RequestCode.Length == 0), rows, cancellationToken));
        var missionCodes = new Queue<string>(await codes.NextCodesAsync(PublicCode.Mission, rows.Sum(row => row.Parts.Count), cancellationToken));
        var missions = new List<Mission>();
        foreach (var row in rows)
        {
            var item = row.Item!;
            var department = row.Department!;
            var code = row.Input.RequestCode.Length > 0 ? row.Input.RequestCode : newCodes.Dequeue();
            var note = row.Input.Note.Length > 0 ? row.Input.Note : null;
            // Rows with the same code belong to one request, also when the request was created by an earlier file.
            if (!requests.TryGetValue(code, out var request))
            {
                request = new Request { Id = Guid.NewGuid(), RequestCode = code, ZoneId = department.ZoneId, BatchId = batch.Id, Source = batch.Source,
                    CreatedByUserId = userId, CreatedAt = now, Note = note };
                db.Requests.Add(request);
                requests.Add(code, request);
            }
            for (var part = 0; part < row.Parts.Count; part++)
                missions.Add(new Mission { Id = Guid.NewGuid(), MissionCode = missionCodes.Dequeue(), MissionTypeId = item.MissionTypeId,
                    ZoneId = department.ZoneId, BatchId = batch.Id, RequestId = request.Id, RequestCode = code, FromLocationId = row.Pickup!.Id,
                    ToLocationId = department.Id, ItemId = item.Id, Quantity = row.Parts[part], PartNo = part + 1, PartCount = row.Parts.Count,
                    Priority = row.Priority, Status = MissionStatus.Pending, CreatedByUserId = userId, CreatedAt = now, DeadlineAt = row.DeadlineAt,
                    Note = note, ItemCodeSnapshot = item.Code, ItemNameSnapshot = item.Name, UnitSnapshot = item.Unit, PackagingSnapshot = item.Packaging,
                    KgPerUnitSnapshot = item.KgPerUnit, WeightKgSnapshot = row.Parts[part] * item.KgPerUnit });
        }
        db.Missions.AddRange(missions);
        return missions;
    }

    private async Task<Dictionary<string, Request>> LoadRequestsAsync(IReadOnlyList<RequestRow> rows, CancellationToken cancellationToken)
    {
        var typed = rows.Select(row => row.Input.RequestCode).Where(code => code.Length > 0).Distinct().ToArray();
        return await db.Requests.AsNoTracking().Where(request => typed.Contains(request.RequestCode))
            .ToDictionaryAsync(request => request.RequestCode, cancellationToken);
    }

    // A hospital may have used a code of the sequence in an earlier file or in this one.
    private async Task<List<string>> NewRequestCodesAsync(int count, IReadOnlyList<RequestRow> rows, CancellationToken cancellationToken)
    {
        var free = new List<string>();
        var typed = rows.Select(row => row.Input.RequestCode).ToHashSet();
        while (free.Count < count)
        {
            var candidates = await codes.NextCodesAsync(PublicCode.Request, count - free.Count, cancellationToken);
            var taken = await db.Requests.Where(request => candidates.Contains(request.RequestCode)).Select(request => request.RequestCode)
                .ToListAsync(cancellationToken);
            free.AddRange(candidates.Except(taken).Except(typed));
        }
        return free;
    }
}
