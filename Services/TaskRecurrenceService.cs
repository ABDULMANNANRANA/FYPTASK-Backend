using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Services;

/// <summary>
/// ============================================================
/// RECURRING TASK ENGINE
/// ============================================================
///
/// Responsibilities
///   1. Turn a create-task request into a series row (Models/TaskRecurrence).
///   2. Work out the NEXT date of a series from its rule — never by adding
///      a fixed number of hours, always by walking the calendar.
///   3. Build the next occurrence (an ordinary Tasks row) when the current
///      occurrence is completed.
///   4. Decide who may edit / stop / resume a series.
///
/// Nothing here changes the behaviour of a non-recurring task: every method
/// is only reached when Tasks.RecurrenceSeriesId is set.
///
/// TIMEZONE
///   Dates and times are local wall-clock values, exactly like the rest of
///   this API (DueDate is a DateOnly, DueTime is a TimeOnly, CreatedAt uses
///   DateTime.Now). Only the temporary-member expiry columns are UTC.
///   "Today" therefore comes from DateTime.Now, not UtcNow.
///
/// CONCURRENCY
///   The database carries a filtered unique index
///   UX_Tasks_Recurrence_Occurrence on (RecurrenceSeriesId, OccurrenceDate).
///   Two simultaneous completion requests can therefore never insert the
///   same occurrence twice — the loser gets a duplicate-key error which is
///   swallowed here and resolved to the row the winner created.
/// </summary>
public sealed class TaskRecurrenceService
{
    private readonly TodoSmartAlertsContext _context;

    public TaskRecurrenceService(TodoSmartAlertsContext context)
    {
        _context = context;
    }

    // ============================================================
    // TYPES
    // ============================================================
    /// <summary>
    /// Canonical recurrence type.
    ///   null      -> the field was not supplied at all (leave whatever the
    ///                task already has)
    ///   ""        -> explicitly "does not repeat" / "stop repeating"
    ///   Daily/Weekly/Monthly -> the rule
    /// </summary>
    public static string? NormaliseType(string? raw)
    {
        if (raw == null)
        {
            return null;
        }

        if (raw.Trim().Length == 0)
        {
            return string.Empty;
        }

        var value = raw.Trim();

        if (value.Equals(TaskRecurrenceTypes.Daily, StringComparison.OrdinalIgnoreCase))
        {
            return TaskRecurrenceTypes.Daily;
        }

        if (value.Equals(TaskRecurrenceTypes.Weekly, StringComparison.OrdinalIgnoreCase))
        {
            return TaskRecurrenceTypes.Weekly;
        }

        if (value.Equals(TaskRecurrenceTypes.Monthly, StringComparison.OrdinalIgnoreCase))
        {
            return TaskRecurrenceTypes.Monthly;
        }

        // "None" / "DoesNotRepeat" are accepted on the way in as "no series".
        if (value.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("DoesNotRepeat", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Never", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("no", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return null;
    }

    // ============================================================
    // WEEKDAY PARSING  (ISO: 1 = Monday ... 7 = Sunday)
    // ============================================================
    public static IReadOnlyList<int> ParseDays(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<int>();
        }

        return raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) ? day : 0)
            .Where(day => day is >= 1 and <= 7)
            .Distinct()
            .OrderBy(day => day)
            .ToList();
    }

    public static string FormatDays(IEnumerable<int> days)
    {
        var normalised = days
            .Where(day => day is >= 1 and <= 7)
            .Distinct()
            .OrderBy(day => day)
            .ToList();

        return string.Join(",", normalised);
    }

    /// <summary>ISO weekday for a date (1 = Monday ... 7 = Sunday).</summary>
    public static int IsoWeekday(DateOnly date)
    {
        // DayOfWeek: Sunday = 0 ... Saturday = 6
        return date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
    }

    private static readonly string[] WeekdayNames =
    {
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"
    };

    public static string WeekdayName(int isoDay)
    {
        return isoDay is >= 1 and <= 7 ? WeekdayNames[isoDay - 1] : string.Empty;
    }

    // ============================================================
    // NEXT DATE
    // ============================================================

    /// <summary>
    /// The next date of the rule strictly AFTER <paramref name="afterDate"/>,
    /// and never before <paramref name="notBefore"/>.
    ///
    /// notBefore is normally "tomorrow": completing an occurrence today must
    /// never immediately create a second task for today, and a completion
    /// that arrives late must not flood the dashboard with every date the
    /// user missed — it simply jumps forward to the next valid future date.
    /// </summary>
    public static DateOnly NextDate(
        string recurrenceType,
        string? daysOfWeek,
        int? dayOfMonth,
        DateOnly afterDate,
        DateOnly notBefore)
    {
        var days = ParseDays(daysOfWeek);

        switch ((recurrenceType ?? string.Empty).Trim())
        {
            case TaskRecurrenceTypes.Daily:
                {
                    var candidate = afterDate.AddDays(1);
                    return candidate < notBefore ? notBefore : candidate;
                }

            case TaskRecurrenceTypes.Weekly:
                {
                    if (days.Count == 0)
                    {
                        // Defensive: an active weekly series always has at least
                        // one day, but fall back to the same weekday as the
                        // occurrence that was just completed.
                        days = new List<int> { IsoWeekday(afterDate) };
                    }

                    var cursor = afterDate.AddDays(1);

                    // Walk the calendar day by day — never add 7 days blindly,
                    // otherwise multi-day weekly rules drift.
                    for (var step = 0; step < 400; step++)
                    {
                        if (days.Contains(IsoWeekday(cursor)) && cursor >= notBefore)
                        {
                            return cursor;
                        }

                        cursor = cursor.AddDays(1);
                    }

                    return afterDate.AddDays(7);
                }

            case TaskRecurrenceTypes.Monthly:
                {
                    var day = Math.Clamp(dayOfMonth ?? afterDate.Day, 1, 31);
                    var cursor = new DateOnly(afterDate.Year, afterDate.Month, 1);

                    for (var step = 0; step < 240; step++)
                    {
                        // A 31st in February becomes the 28th/29th, in April the
                        // 30th — "last valid day of shorter months".
                        var clamped = Math.Min(day, DateTime.DaysInMonth(cursor.Year, cursor.Month));
                        var candidate = new DateOnly(cursor.Year, cursor.Month, clamped);

                        if (candidate > afterDate && candidate >= notBefore)
                        {
                            return candidate;
                        }

                        cursor = cursor.AddMonths(1);
                    }

                    return afterDate.AddMonths(1);
                }

            default:
                return afterDate.AddDays(1);
        }
    }

    /// <summary>Next date for a stored series, relative to one occurrence date.</summary>
    public static DateOnly NextDateForSeries(TaskRecurrence series, DateOnly afterDate, DateOnly today)
    {
        return NextDate(
            series.RecurrenceType,
            series.DaysOfWeek,
            series.DayOfMonth,
            afterDate,
            today.AddDays(1));
    }

    // ============================================================
    // HUMAN DESCRIPTION  ("Repeats every Monday")
    // ============================================================
    public static string Describe(string? recurrenceType, string? daysOfWeek, int? dayOfMonth)
    {
        switch ((recurrenceType ?? string.Empty).Trim())
        {
            case TaskRecurrenceTypes.Daily:
                return "Repeats daily";

            case TaskRecurrenceTypes.Weekly:
                {
                    var days = ParseDays(daysOfWeek);

                    if (days.Count == 0)
                    {
                        return "Repeats weekly";
                    }

                    if (days.Count == 7)
                    {
                        return "Repeats every day";
                    }

                    var names = days.Select(WeekdayName).ToList();

                    return names.Count == 1
                        ? $"Repeats every {names[0]}"
                        : $"Repeats every {string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
                }

            case TaskRecurrenceTypes.Monthly:
                return dayOfMonth.HasValue
                    ? $"Repeats monthly on the {Ordinal(dayOfMonth.Value)}"
                    : "Repeats monthly";

            default:
                return "Does not repeat";
        }
    }

    private static string Ordinal(int value)
    {
        var suffix = value % 100 is 11 or 12 or 13
            ? "th"
            : (value % 10) switch
            {
                1 => "st",
                2 => "nd",
                3 => "rd",
                _ => "th"
            };

        return $"{value}{suffix}";
    }

    // ============================================================
    // VALIDATION  (returns a user-facing message, or null when valid)
    // ============================================================
    public static string? ValidateRule(string recurrenceType, IReadOnlyCollection<int> days, int? dayOfMonth)
    {
        if (recurrenceType == TaskRecurrenceTypes.Weekly && (days == null || days.Count == 0))
        {
            return "Select at least one weekday for a weekly recurring task.";
        }

        if (recurrenceType == TaskRecurrenceTypes.Weekly && days.Any(day => day is < 1 or > 7))
        {
            return "Weekdays must be between 1 (Monday) and 7 (Sunday).";
        }

        if (recurrenceType == TaskRecurrenceTypes.Monthly && (!dayOfMonth.HasValue || dayOfMonth.Value is < 1 or > 31))
        {
            return "Select a day of the month between 1 and 31 for a monthly recurring task.";
        }

        return null;
    }

    // ============================================================
    // AUTHORISATION
    //   personal series : creator only (same rule as PUT api/Managment/{id})
    //   group series    : creator, or any live member of that group
    // ============================================================
    public async Task<bool> CanManageAsync(TaskRecurrence series, int userId, CancellationToken cancellationToken = default)
    {
        if (series.CreatedBy == userId)
        {
            return true;
        }

        if (!series.GroupId.HasValue)
        {
            return false;
        }

        var utcNow = TemporaryMembers.NowUtc();

        return await _context.GroupMembers
            .Where(m => m.GroupId == series.GroupId.Value && m.UserId == userId)
            .WhereLive(utcNow)
            .AnyAsync(cancellationToken);
    }

    /// <summary>Can this user even SEE the series history?</summary>
    public async Task<bool> CanViewAsync(TaskRecurrence series, int userId, CancellationToken cancellationToken = default)
    {
        if (series.CreatedBy == userId || series.AssignedTo == userId)
        {
            return true;
        }

        if (!series.GroupId.HasValue)
        {
            return false;
        }

        var utcNow = TemporaryMembers.NowUtc();

        var isMember = await _context.GroupMembers
            .Where(m => m.GroupId == series.GroupId.Value && m.UserId == userId)
            .WhereLive(utcNow)
            .AnyAsync(cancellationToken);

        if (isMember)
        {
            return true;
        }

        return await _context.GroupsUsers.AnyAsync(g => g.Id == series.GroupId.Value && g.CreatedBy == userId, cancellationToken);
    }

    // ============================================================
    // GENERATION
    // ============================================================

    /// <summary>
    /// Called after a task has been marked Done. Creates the next occurrence
    /// of its series and returns it, or null when nothing should be created
    /// (no series, series stopped, group gone, duplicate request...).
    ///
    /// The caller owns the transaction and the SaveChanges call, so a
    /// failure here can never leave the completion half-written.
    /// </summary>
    public async Task<Models.Task?> GenerateNextOccurrenceAsync(
        Models.Task completedTask,
        CancellationToken cancellationToken = default)
    {
        if (completedTask?.RecurrenceSeriesId == null)
        {
            return null;
        }

        var series = await _context.TaskRecurrences
            .FirstOrDefaultAsync(s => s.Id == completedTask.RecurrenceSeriesId.Value, cancellationToken);

        if (series == null)
        {
            return null;
        }

        // A group that no longer exists can never receive another occurrence.
        if (series.GroupId.HasValue)
        {
            var groupExists = await _context.GroupsUsers
                .AnyAsync(g => g.Id == series.GroupId.Value, cancellationToken);

            if (!groupExists)
            {
                series.IsActive = false;
                series.UpdatedAt = DateTime.Now;
                return null;
            }
        }

        // ---- duplicate / late-arriving requests ----
        // If an occurrence for the computed date already exists (two
        // simultaneous "done" calls), just hand the existing one back.
        var anchor = completedTask.OccurrenceDate
            ?? completedTask.DueDate
            ?? DateOnly.FromDateTime(DateTime.Now);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var nextDate = NextDateForSeries(series, anchor, today);

        return await GenerateForDateAsync(series, nextDate, cancellationToken);
    }

    /// <summary>
    /// Creates the occurrence of <paramref name="series"/> for one specific
    /// date. Used by completion (next date) and by resume (first date after
    /// the rule was switched back on).
    ///
    /// Idempotent: if the date is already taken — by an earlier request, by a
    /// simultaneous one, or by history — the existing row is returned instead
    /// of a second one being written.
    /// </summary>
    public async Task<Models.Task?> GenerateForDateAsync(
        TaskRecurrence series,
        DateOnly occurrenceDate,
        CancellationToken cancellationToken = default)
    {
        if (series == null || !series.IsActive)
        {
            return null;
        }

        var alreadyExists = await _context.Tasks
            .AsNoTracking()
            .AnyAsync(t => t.RecurrenceSeriesId == series.Id && t.OccurrenceDate == occurrenceDate, cancellationToken);

        if (alreadyExists)
        {
            return await _context.Tasks
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.RecurrenceSeriesId == series.Id && t.OccurrenceDate == occurrenceDate, cancellationToken);
        }

        var next = await BuildOccurrenceAsync(series, occurrenceDate, cancellationToken);

        _context.Tasks.Add(next);

        series.NextOccurrenceDate = occurrenceDate;
        series.UpdatedAt = DateTime.Now;

        try
        {
            // Same transaction as the caller (completion or resume), so the
            // occurrence and the state change commit together or not at all.
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Lost a race against a simultaneous request (the unique index
            // rejected the duplicate). Drop our pending rows and resolve to
            // the occurrence the other request created.
            DetachPendingOccurrence(next);

            return await _context.Tasks
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.RecurrenceSeriesId == series.Id && t.OccurrenceDate == occurrenceDate, cancellationToken);
        }

        return next;
    }

    /// <summary>Where does the rule continue from? (newest occurrence in the series)</summary>
    public async Task<DateOnly?> LatestOccurrenceDateAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var dates = await _context.Tasks
            .Where(t => t.RecurrenceSeriesId == seriesId)
            .OrderByDescending(t => t.OccurrenceDate)
            .Select(t => t.OccurrenceDate ?? t.DueDate)
            .FirstOrDefaultAsync(cancellationToken);

        return dates;
    }

    private void DetachPendingOccurrence(Models.Task pending)
    {
        foreach (var mention in pending.TaskMentions.ToList())
        {
            _context.Entry(mention).State = EntityState.Detached;
        }

        foreach (var notification in pending.Notifications.ToList())
        {
            _context.Entry(notification).State = EntityState.Detached;
        }

        _context.Entry(pending).State = EntityState.Detached;
    }

    /// <summary>
    /// Builds (but does not save) one occurrence of a series, including the
    /// notifications and mentions that the existing creation workflow would
    /// have produced for a brand-new task.
    /// </summary>
    public async Task<Models.Task> BuildOccurrenceAsync(
        TaskRecurrence series,
        DateOnly occurrenceDate,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;

        var next = new Models.Task
        {
            Title = series.Title,
            Description = series.Description,
            IsTimeBased = series.IsTimeBased,
            DueDate = occurrenceDate,
            DueTime = series.IsTimeBased ? series.DueTime : null,

            GroupId = series.GroupId,
            CreatedBy = series.CreatedBy,
            AssignedTo = series.AssignedTo,

            Latitude = series.Latitude,
            Longitude = series.Longitude,
            GeofenceRadiusMeters = series.GeofenceRadiusMeters,
            GeofenceEnabled = series.GeofenceEnabled,

            // Every generated occurrence starts its life unscheduled and
            // unfinished, exactly like a freshly created task.
            Status = "Pending",
            IsGroupArrival = false,
            GroupArrivalStatus = null,
            ArrivalNotified = false,

            CreatedAt = now,
            UpdatedAt = now,

            RecurrenceSeriesId = series.Id,
            OccurrenceDate = occurrenceDate
        };

        // ---- copy mentions that are still valid ----
        var sourceTaskId = await _context.Tasks
            .Where(t => t.RecurrenceSeriesId == series.Id)
            .OrderByDescending(t => t.Id)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (sourceTaskId.HasValue && series.GroupId.HasValue)
        {
            var utcNow = TemporaryMembers.NowUtc();

            var mentionIds = await _context.TaskMentions
                .Where(m => m.TaskId == sourceTaskId.Value)
                .Select(m => m.MentionedUserId)
                .Distinct()
                .ToListAsync(cancellationToken);

            if (mentionIds.Count > 0)
            {
                var stillPresent = await _context.GroupMembers
                    .Where(m => m.GroupId == series.GroupId.Value &&
                                m.UserId != null &&
                                mentionIds.Contains(m.UserId.Value) &&
                                m.User != null &&
                                m.User.IsActive == true)
                    .WhereLive(utcNow)
                    .Select(m => m.UserId!.Value)
                    .Distinct()
                    .ToListAsync(cancellationToken);

                foreach (var mentionedUserId in stillPresent)
                {
                    // Added through the navigation so the new task's identity
                    // (not yet assigned) is filled in by EF on insert.
                    next.TaskMentions.Add(new TaskMention
                    {
                        MentionedUserId = mentionedUserId,
                        MentionedBy = series.CreatedBy,
                        MentionedAt = now
                    });
                }
            }
        }

        // ---- copy dependencies (Task 4) ----
        // A generated occurrence inherits the latest occurrence's
        // prerequisites, mirroring the mention copy above. The new
        // task has no incoming edges yet, so copying its outgoing
        // edges cannot create a cycle.
        if (sourceTaskId.HasValue)
        {
            var prerequisiteIds = await _context.TaskDependencies.AsNoTracking()
                .Where(d => d.TaskId == sourceTaskId.Value)
                .Select(d => d.DependsOnTaskId)
                .ToListAsync(cancellationToken);

            foreach (var prerequisiteId in prerequisiteIds)
            {
                next.Dependencies.Add(new TaskDependency
                {
                    DependsOnTaskId = prerequisiteId,
                    CreatedBy = series.CreatedBy,
                    CreatedAt = now
                });
            }
        }

        // ---- notifications: the same rules CreateTask already uses ----
        var creatorName = await _context.Users.AsNoTracking()
            .Where(u => u.Id == series.CreatedBy)
            .Select(u => ((u.FirstName ?? "") + " " + (u.LastName ?? "")).Trim())
            .FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(creatorName))
        {
            creatorName = "A contact";
        }

        var schedule = Describe(series.RecurrenceType, series.DaysOfWeek, series.DayOfMonth);

        if (series.GroupId.HasValue)
        {
            var groupName = await _context.GroupsUsers
                .Where(g => g.Id == series.GroupId.Value)
                .Select(g => g.Name)
                .FirstOrDefaultAsync(cancellationToken);

            var utcNow = TemporaryMembers.NowUtc();

            var memberIds = await _context.GroupMembers
                .Where(m => m.GroupId == series.GroupId.Value &&
                            m.UserId != null &&
                            m.UserId != series.CreatedBy)
                .WhereLive(utcNow)
                .Select(m => m.UserId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var receiverId in memberIds)
            {
                QueueNotification(
                    next,
                    new Notification
                    {
                        UserId = receiverId,
                        SenderId = series.CreatedBy,
                        Type = "TaskCreated",
                        Message = $"{creatorName} created the recurring task \"{next.Title}\"" +
                                  (string.IsNullOrWhiteSpace(groupName) ? "." : $" in group \"{groupName}\".") +
                                  $" ({schedule}.)"
                    });
            }
        }
        else if (series.AssignedTo.HasValue && series.AssignedTo.Value != series.CreatedBy)
        {
            QueueNotification(
                next,
                new Notification
                {
                    UserId = series.AssignedTo.Value,
                    SenderId = series.CreatedBy,
                    Type = "TaskAssigned",
                    Message = $"{creatorName} assigned the recurring task \"{next.Title}\" to you. ({schedule}.)"
                });
        }
        else
        {
            QueueNotification(
                next,
                new Notification
                {
                    UserId = series.CreatedBy,
                    SenderId = series.CreatedBy,
                    Type = "TaskCreated",
                    Message = $"The recurring task \"{next.Title}\" is due again. ({schedule}.)"
                });
        }

        return next;
    }

    /// <summary>
    /// Notifications of a generated occurrence are added to the change
    /// tracker pointing at the new task's navigation reference, so they are
    /// written with the correct (not yet materialised) task id in one
    /// SaveChanges round-trip.
    /// </summary>
    private static void QueueNotification(Models.Task task, Notification notification)
    {
        notification.IsRead = false;
        notification.SentAt = DateTime.Now;

        task.Notifications.Add(notification);
    }
}
