using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Imports;

/// <summary>
/// The floors a hospital file has rows for: only their Operators see it and are told. A file never changes, so it is opened once. No floor means
/// that no row names a known department, or that the file cannot be read: then every floor sees it, so that somebody finds out.
/// </summary>
public sealed class HospitalFileFloors(IExcelImportParser parser)
{
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<string>> departments = new();

    public async Task<ILookup<Guid, string>> OfAsync(RobotMissionDbContext db, IReadOnlyCollection<Guid> files, CancellationToken ct)
    {
        var unread = files.Where(id => !departments.ContainsKey(id)).ToList();
        if (unread.Count > 0)
            foreach (var file in await db.HospitalFiles.AsNoTracking().Where(file => unread.Contains(file.Id)).Select(file => new { file.Id, file.Content }).ToListAsync(ct))
                departments[file.Id] = Departments(file.Content);
        var floors = (await db.Locations.AsNoTracking().Where(location => location.IsActive && location.Zone.IsActive)
            .Select(location => new { location.Code, Floor = location.Zone.Code }).ToListAsync(ct)).ToLookup(location => location.Code, location => location.Floor);
        return files.SelectMany(id => departments.GetValueOrDefault(id, []).SelectMany(code => floors[code]).Distinct().Select(floor => (id, floor)))
            .ToLookup(pair => pair.id, pair => pair.floor);
    }

    private IReadOnlyList<string> Departments(byte[] content)
    {
        try
        {
            using var stream = new MemoryStream(content, writable: false);
            return parser.Parse(stream).Rows.Select(row => row.Department).Distinct().ToList();
        }
        catch (ImportException) { return []; }
    }
}
