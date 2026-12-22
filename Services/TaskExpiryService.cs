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
///   CreatedAt/UpdatedAt use DateTime.Now — local wall-clock time).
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

        var now = DateTime.Now;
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