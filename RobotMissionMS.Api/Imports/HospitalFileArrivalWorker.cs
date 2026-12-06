using Microsoft.EntityFrameworkCore;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Common;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Api.Imports;

/// <summary>
/// A hospital file counts from its ReceivedAt (the demo data drops them 7 minutes apart like engine.js). When one arrives: import.received
/// and the toast of emit('file'). Files that arrived while the API was off are only listed.
/// </summary>
public sealed class HospitalFileArrivalWorker(IServiceScopeFactory scopes, IOperationsRealtimePublisher realtime, IToastPublisher toasts, TimeProvider clock,
    ILogger<HospitalFileArrivalWorker> logger) : BackgroundService
{
    private DateTime last = clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Hospital file arrival cycle failed."); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>();
        var files = await db.HospitalFiles.AsNoTracking().Where(file => file.ReceivedAt > last && file.ReceivedAt <= now).OrderBy(file => file.ReceivedAt)
            .Select(file => new { file.FileCode, file.FileName, file.SenderName, file.RowCount }).ToListAsync(ct);
        last = now;
        foreach (var file in files)
        {
            // The inbox is shared by every floor.
            await realtime.PublishAsync("import.received", null, new { fileId = file.FileCode, fileName = file.FileName, sender = file.SenderName, rows = file.RowCount }, ct);
            await toasts.ToastAsync(null, $"Bệnh viện gửi file mới: {file.FileName} ({file.SenderName}, {file.RowCount} dòng)", "file", "SC-10", ct);
        }
    }
}
