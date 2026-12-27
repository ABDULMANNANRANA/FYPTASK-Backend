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
/// CLOCK CUTOVER CHECK
/// ============================================================
///
/// The build now stores instants in UTC (Services/AppClock.cs). A database
/// that was written by the previous build still holds PKT wall-clock values,
/// and the failure mode is nasty: assignment offers look five hours from
/// their deadline, attendance sessions look five hours from opening, and
/// nothing throws. Silent wrongness is worse than a crash.
///
/// This check runs once at startup, looks for the marker row that
/// database/migrations/20261227090000_ConvertLocalTimestampsToUtc.sql
/// writes into __EFMigrationsHistory, and logs ONE loud warning if the
/// conversion has not been applied. It never throws, never blocks startup
/// and never modifies data — a brand-new database is empty, so "no marker,
/// no rows" is a perfectly valid state and is detected and ignored.
/// ============================================================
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

            if (applied > 0)
            {
                logger.LogInformation(
                    "Clock cutover verified: legacy timestamps were converted to UTC.");
                return;
            }

            logger.LogWarning(
                "================ CLOCK CUTOVER NOT APPLIED ================\n" +
                "This database still contains timestamps written in the server's LOCAL time, " +
                "but the API now reads and writes UTC.\n" +
                "Until the conversion runs, assignment deadlines, attendance windows and " +
                "temporary-member expiry will be off by the server's UTC offset.\n" +
                "FIX: stop the API and run\n" +
                "     database/migrations/20261227090000_ConvertLocalTimestampsToUtc.sql\n" +
                "See docs/DATETIME_AUDIT.md for the full classification.\n" +
                "===========================================================");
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