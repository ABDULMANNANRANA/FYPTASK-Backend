using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

/// <summary>
/// Background sweep for group attendance (mirrors TaskExpiryService):
/// every 60 seconds it
///   1. sends one-time "starting soon" notifications, and
///   2. finalises sessions whose window has ended (Absent / Incomplete
///      records + notifications, exactly once via the conditional
///      status claim in AttendanceService.FinalizeSessionAsync).
/// Reads are also lazily finalised by the controller, so a record can
/// never *display* as Scheduled after the end even between sweeps —
/// this service exists so notifications happen even when nobody
/// opens the app, the same reason TemporaryMemberSweeper exists.
/// Never throws out of the loop.
/// </summary>
public sealed class AttendanceSessionFinalizer(
    IServiceScopeFactory scopeFactory,
    ILogger<AttendanceSessionFinalizer> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(InitialDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        await RunSafelyAsync(stoppingToken);

        using var timer = new PeriodicTimer(CheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunSafelyAsync(stoppingToken);
        }
    }

    private async Task RunSafelyAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TodoSmartAlertsContext>();
            var attendance = scope.ServiceProvider.GetRequiredService<AttendanceService>();

            var notified = await attendance.NotifyApproachingSessionsAsync(stoppingToken);
            if (notified > 0)
            {
                logger.LogInformation("Attendance: starting-soon sent for {Count} session(s).", notified);
            }

            var utcNow = DateTime.UtcNow;
            var endedIds = await db.AttendanceSessions.AsNoTracking()
                .Where(s => s.Status == AttendanceSessionStatuses.Scheduled && s.EndAtUtc <= utcNow)
                .Select(s => s.Id)
                .ToListAsync(stoppingToken);

            foreach (var sessionId in endedIds)
            {
                await attendance.FinalizeSessionAsync(sessionId, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "AttendanceSessionFinalizer sweep failed.");
        }
    }
}
