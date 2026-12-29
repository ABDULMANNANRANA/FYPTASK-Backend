using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

// ============================================================
// TEMPORARY MEMBER SWEEPER
// ------------------------------------------------------------
// Deletes temporary group members once their 24-hour window has
// passed. Runs on a hosted background loop, so expiry happens
// even when nobody opens the app.
//
// DESIGN NOTES
//
// 1. READ PATHS ARE ALREADY SAFE WITHOUT THIS.
//    Every endpoint that lists or counts members filters on
//    "not expired" (TemporaryMembers.WhereLive). So an expired
//    member is invisible the instant the clock passes,
//    regardless of whether this sweeper has run. This service
//    exists to reclaim the row and make the deletion permanent,
//    not to make the feature correct.
//
// 2. UTC ONLY.
//    ExpiresAtUtc is compared against AppClock.Now — never
//    AppClock.Now. The rest of this schema stores local time,
//    so this file deliberately does not follow that
//    convention. Mixing the two shifts every countdown by the
//    server's UTC offset.
//
// 3. NEVER THROWS OUT OF THE LOOP.
//    A failed pass (SQL Server down, network blip) logs and
//    waits for the next tick. An unhandled exception inside
//    BackgroundService.ExecuteAsync would stop the host.
//
// 4. BOUNDED BATCHES.
//    Deletes at most BatchSize rows per pass so a large backlog
//    cannot hold a long lock on GroupMembers.
//
// 5. TASKS ARE RELEASED, NOT DELETED.
//    Group tasks assigned to a departing temporary member go
//    back to unassigned (AssignedTo = NULL) so the work
//    survives and can be picked again — the same behaviour
//    LeaveGroup already implements.
//
// 6. ONLY CAPTURED SCALARS ARE USED.
//    ExecuteUpdateAsync / ExecuteDeleteAsync bypass the change
//    tracker and run immediately, so this file works from plain
//    int/string lists and never relies on tracked entities
//    staying in sync. That also keeps it EF-provider agnostic
//    (SQL Server in production, SQLite in integration tests).
// ============================================================

public sealed class TemporaryMemberSweeper(
    IServiceScopeFactory scopeFactory,
    ILogger<TemporaryMemberSweeper> logger) : BackgroundService
{
    /// <summary>How often the sweeper looks for expired members.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    /// <summary>Maximum rows removed in a single pass.</summary>
    private const int BatchSize = 500;

    /// <summary>Also releases group tasks assigned to a departing guest.</summary>
    private const bool ReleaseTasksOnExpiry = true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give the host a moment to finish starting (DI warmup, schema
        // preflight) before the first pass touches the database.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Never let a bad pass kill the loop.
                logger.LogError(
                    ex,
                    "Temporary member sweep failed. Will retry in {Interval}.",
                    SweepInterval);
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// One pass: remove every temporary member whose window has closed.
    /// Public so an integration test — or a manual admin trigger — can force
    /// a sweep without waiting for the timer.
    /// Returns the number of members removed.
    /// </summary>
    public async Task<int> SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TodoSmartAlertsContext>();

        var nowPkt = AppClock.Now;

        // Capture only the scalars the sweep needs, then work from those.
        var expired = await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.IsTemporary && m.ExpiresAtUtc != null && m.ExpiresAtUtc <= nowPkt)
            .OrderBy(m => m.ExpiresAtUtc)
            .Take(BatchSize)
            .Select(m => new
            {
                m.Id,
                m.GroupId,
                m.UserId
            })
            .ToListAsync(cancellationToken);

        if (expired.Count == 0)
        {
            return 0;
        }

        var expiredIds = expired.Select(m => m.Id).ToList();
        var groupIds = expired.Select(m => m.GroupId).Distinct().ToList();

        var departingUserIds = expired
            .Where(m => m.UserId.HasValue)
            .Select(m => m.UserId!.Value)
            .Distinct()
            .ToList();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (ReleaseTasksOnExpiry && departingUserIds.Count > 0)
            {
                // Only open tasks lose their assignee. Completed tasks keep
                // it so history stays accurate.
                await db.Tasks
                    .Where(t => t.GroupId != null
                                && groupIds.Contains(t.GroupId.Value)
                                && t.AssignedTo != null
                                && departingUserIds.Contains(t.AssignedTo.Value)
                                && t.Status != "Done")
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(t => t.AssignedTo, (int?)null)
                            .SetProperty(t => t.UpdatedAt, AppClock.Now),
                        cancellationToken);
            }

            // Delete the membership rows. Re-checking the expiry predicate
            // here means a member re-added between the read and the delete
            // cannot be removed by a stale pass.
            var removed = await db.GroupMembers
                .Where(m => expiredIds.Contains(m.Id)
                            && m.IsTemporary
                            && m.ExpiresAtUtc != null
                            && m.ExpiresAtUtc <= nowPkt)
                .ExecuteDeleteAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            if (removed > 0)
            {
                logger.LogInformation(
                    "Temporary membership sweep removed {Removed} expired member(s) at {Now:o} (PKT).",
                    removed,
                    nowPkt);
            }

            return removed;
        }
        catch (Exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
