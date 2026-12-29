using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

/// <summary>
/// Centralized background service that automatically expires overdue
/// personal and group tasks even when the React Native app is closed.
///
/// Supported task types:
///   - Personal Time-Based (DueDate + DueTime)
///   - Personal Non-Time-Based / date-only (expires after DueDate ends)
///   - Personal Location-Based (expires by deadline; disables GeofenceEnabled)
///   - Personal Recurring (expires only current occurrence; generates next)
///   - Group Time-Based / Non-Time-Based / Location-Based / Recurring
///   - Group Location-Based Arrival Tasks (expires only if not AllArrived)
///
/// TIMEZONE:
///   Matches the rest of this API (DueDate is DateOnly, DueTime is TimeOnly,
///   CreatedAt/UpdatedAt use AppClock.Now — local wall-clock time).
/// </summary>
public sealed class TaskExpiryService(
    IServiceScopeFactory scopeFactory,
    ILogger<TaskExpiryService> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Run once immediately after startup delay, then on a fixed interval.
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
            int expiredCount = await ExpireOverdueTasksAsync(stoppingToken);
            if (expiredCount > 0)
            {
                logger.LogInformation(
                    "TaskExpiryService expired {Count} overdue task(s).",
                    expiredCount);
            }

            // Dependency rule: an EXPIRED task can never become Done again, so a
            // dependency pointing at it would block the dependent task forever.
            // Such links are removed here (and kept in the dependency history).
            // Runs on EVERY sweep — not only when something expired this minute —
            // so links pointing at already-expired tasks are cleaned up too.
            int detached = await DetachDependenciesOnExpiredPrerequisitesAsync(stoppingToken);
            if (detached > 0)
            {
                logger.LogInformation(
                    "TaskExpiryService removed {Count} dependency link(s) whose prerequisite had expired.",
                    detached);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "TaskExpiryService failed during expiry sweep.");
        }
    }

    public async Task<int> ExpireOverdueTasksAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TodoSmartAlertsContext>();
        var recurrenceService = scope.ServiceProvider.GetRequiredService<TaskRecurrenceService>();

        var now = AppClock.Now;
        var today = DateOnly.FromDateTime(now);

        // Fetch only incomplete tasks that have a DueDate.
        // Done, Completed, Cancelled, Ignored, and already-Expired tasks are excluded.
        // Dynamically blocked tasks remain Pending/Snoozed in SQL, so they are included
        // and will expire if their actual deadline passes while still incomplete.
        var candidates = await db.Tasks
            .Where(t =>
                t.DueDate != null &&
                t.Status != "Done" &&
                t.Status != "Completed" &&
                t.Status != "Cancelled" &&
                t.Status != "Ignored" &&
                t.Status != "Expired")
            .ToListAsync(ct);

        if (candidates.Count == 0)
        {
            return 0;
        }

        var overdue = candidates
            .Where(t => IsOverdue(t, now, today))
            .ToList();

        if (overdue.Count == 0)
        {
            return 0;
        }

        int expiredCount = 0;

        foreach (var task in overdue)
        {
            // Group Arrival safety check: do NOT expire if all required members
            // have already satisfied the arrival condition.
            if (task.IsGroupArrival &&
                string.Equals(task.GroupArrivalStatus, GroupArrival.AllArrived,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            task.Status = "Expired";
            task.UpdatedAt = now;

            // Stop unnecessary geofence monitoring for location-based tasks.
            if (task.GeofenceEnabled && task.Latitude != null && task.Longitude != null)
            {
                task.GeofenceEnabled = false;
            }

            // Stop unnecessary group arrival tracking.
            if (task.IsGroupArrival)
            {
                task.GroupArrivalStatus = "Expired";
            }

            expiredCount++;
        }

        if (expiredCount == 0)
        {
            return 0;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "TaskExpiryService hit a concurrency conflict while saving expired tasks.");
            return 0;
        }

        // For recurring tasks, generate the next occurrence so the series stays active.
        // Expiring one occurrence must never expire the entire series.
        var expiredRecurring = overdue
            .Where(t => t.Status == "Expired" && t.RecurrenceSeriesId != null)
            .ToList();

        foreach (var task in expiredRecurring)
        {
            try
            {
                await recurrenceService.GenerateNextOccurrenceAsync(task, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "TaskExpiryService failed to generate next occurrence for recurring task {TaskId} (series {SeriesId}).",
                    task.Id,
                    task.RecurrenceSeriesId);
            }
        }

        return expiredCount;
    }

    /// <summary>
    /// ============================================================
    /// DEPENDENCY CLEAN-UP AFTER EXPIRY  (rule: expired != prerequisite)
    /// ============================================================
    ///
    /// An expired task can never become Done again (this service only moves
    /// Pending/Snoozed -> Expired), so keeping a dependency on it would block
    /// the dependent task FOREVER with no way out for the user.
    ///
    /// Therefore every link whose prerequisite is Expired is :
    ///   1. DELETED  -> the dependent task is free again (drops off the
    ///                   dashboard as blocked),
    ///   2. LOGGED   -> a TaskDependencyLogs row keeps the story visible in
    ///                   the task's dependency history ("removed because
    ///                   the prerequisite expired"), so nothing is silently
    ///                   lost.
    ///
    /// Deletion is committed FIRST so the dependent task is freed even if the
    /// history insert fails (e.g. the log table has not been created yet —
    /// see Database/TaskDependencyLog.sql). History is best effort on purpose:
    /// never let an audit write re-block a user's task.
    /// </summary>
    public async Task<int> DetachDependenciesOnExpiredPrerequisitesAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TodoSmartAlertsContext>();

        var expiredLinks = await db.TaskDependencies
            .Join(
                db.Tasks,
                link => link.DependsOnTaskId,
                prerequisite => prerequisite.Id,
                (link, prerequisite) => new { Link = link, Prerequisite = prerequisite })
            .Where(x => x.Prerequisite.Status == "Expired")
            .Select(x => new
            {
                x.Link.Id,
                x.Link.TaskId,
                x.Link.DependsOnTaskId,
                x.Link.CreatedBy,
                Title = x.Prerequisite.Title,
            })
            .ToListAsync(ct);

        if (expiredLinks.Count == 0)
        {
            return 0;
        }

        // ---- 1. delete the links (this is what frees the dependent task) ----
        var linkIds = expiredLinks.Select(x => x.Id).ToList();

        var links = await db.TaskDependencies
            .Where(link => linkIds.Contains(link.Id))
            .ToListAsync(ct);

        if (links.Count == 0)
        {
            return 0;
        }

        db.TaskDependencies.RemoveRange(links);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(
                ex,
                "TaskExpiryService could not remove {Count} dependency link(s) pointing at expired tasks.",
                links.Count);
            return 0;
        }

        // ---- 2. keep the history (best effort, never blocks the app) ----
        try
        {
            var now = AppClock.Now;

            db.TaskDependencyLogs.AddRange(expiredLinks.Select(x => new TaskDependencyLog
            {
                TaskId = x.TaskId,
                DependsOnTaskId = x.DependsOnTaskId,
                PrerequisiteTitle = string.IsNullOrWhiteSpace(x.Title) ? "(deleted task)" : x.Title!,
                PrerequisiteStatus = "Expired",
                Action = "AutoRemovedOnExpiry",
                Reason = "The prerequisite expired, so this dependency was removed automatically.",
                CreatedBy = x.CreatedBy,
                CreatedAt = now,
            }));

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Dependency links were removed but the dependency history could not be saved. "
                + "Run Database/TaskDependencyLog.sql to create the TaskDependencyLogs table.");
        }

        return links.Count;
    }

    /// <summary>
    /// Accurate local wall-clock deadline comparison:
    ///   - Time-based task (DueTime != null): expired once DueDate + DueTime < now.
    ///   - Date-only task  (DueTime == null): remains active all due day; expires when DueDate < today.
    /// </summary>
    public static bool IsOverdue(Models.Task task, DateTime now, DateOnly today)
    {
        if (!task.DueDate.HasValue)
        {
            return false;
        }

        if (task.DueTime.HasValue)
        {
            var deadline = task.DueDate.Value.ToDateTime(task.DueTime.Value);
            return deadline < now;
        }

        // Date-only: stays active throughout its entire due date.
        return task.DueDate.Value < today;
    }
}