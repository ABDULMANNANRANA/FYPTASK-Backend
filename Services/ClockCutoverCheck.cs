using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TODOLISTAPI.Models;

// Project convention (see Services/*.cs): disambiguate the model called Task.
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

/// <summary>
/// ============================================================
/// CLOCK CUTOVER CHECK (Pakistan time)
/// ============================================================
///
/// The application stores and reads every timestamp as PAKISTAN time
/// (Services/AppClock.cs). A database that was converted to UTC by the
/// earlier UTC cutover script holds UTC values in the same columns, and
/// those would appear five hours behind everywhere.
///
/// This check runs once at startup and logs ONE warning if that UTC
/// conversion marker is present. It never throws, never blocks startup
/// and never modifies data.
/// ============================================================
/// </summary>
public sealed class ClockCutoverCheck(
    IServiceScopeFactory scopeFactory,
    ILogger<ClockCutoverCheck> logger) : BackgroundService
{
    /// <summary>Must match the @MarkerId inside the conversion script.</summary>
    private const string MarkerId = "20261227090000_ConvertLocalTimestampsToUtc";

    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TodoSmartAlertsContext>();

            if (!await db.Database.CanConnectAsync(stoppingToken))
            {
                return;
            }

            // Any pre-existing instant proves the database is not fresh, so the
            // conversion marker is meaningful.
            var hasHistory = await db.Notifications.AnyAsync(stoppingToken);

            if (!hasHistory) return;

            var applied = await db.Database
                .SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS Value FROM dbo.__EFMigrationsHistory WHERE MigrationId = {0}",
                    MarkerId)
                .FirstOrDefaultAsync(stoppingToken);

            if (applied == 0)
            {
                logger.LogInformation("Clock check: database timestamps are Pakistan time.");
                return;
            }

            // Marker present = this database was converted to UTC earlier.
            // Pakistan time is the rule now, so such rows need reverting.
            logger.LogWarning(
                "================ UTC-CONVERTED DATABASE ================\n" +
                "The UTC cutover marker is present, but the API now uses PAKISTAN time (+05:00).\n" +
                "Timestamps written under the UTC build are five hours behind.\n" +
                "Review the revert steps in docs/PAKISTAN_TIME.md before using this database.\n" +
                "=========================================================");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            // A missing __EFMigrationsHistory (database not migrated yet) is
            // expected on a first run; log at debug level only.
            logger.LogDebug(ex, "Clock cutover check could not run.");
        }
    }
}