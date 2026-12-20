using System;
using System.Collections.Generic;

namespace TODOLISTAPI.Models;

/// <summary>
/// One row per recurring task SERIES (the "rule"), not per occurrence.
///
/// Every occurrence is still an ordinary row in the existing Tasks table,
/// so dashboards, reminders, alarms, history, forwarding, group visibility
/// and notifications keep working with no changes to their code paths.
/// An occurrence points back at its rule through Tasks.RecurrenceSeriesId,
/// which is NULL for every pre-existing (non-recurring) task.
///
/// PERSONAL vs GROUP
///   GroupId IS NULL  -> personal series (owned by CreatedBy, optionally
///                       assigned to AssignedTo, exactly like a personal task)
///   GroupId NOT NULL -> group series   (kept attached to that group forever;
///                       occurrences are normal group tasks)
///
/// The series also stores a small TEMPLATE of the task fields so that
/// "edit recurrence" can change what FUTURE occurrences look like without
/// touching history. Title/Description are duplicated here on purpose: a
/// completed occurrence must stay frozen while the series moves on.
///
/// DaysOfWeek is a comma-separated list of ISO weekdays (1 = Monday ...
/// 7 = Sunday), e.g. "1" for every Monday or "2,4" for Tuesday+Thursday.
/// It is only meaningful when RecurrenceType = "Weekly".
///
/// DayOfMonth (1..31) is only meaningful when RecurrenceType = "Monthly".
/// Months shorter than DayOfMonth clamp to their last day (31 -> 28/29/30).
/// </summary>
public partial class TaskRecurrence
{
    public int Id { get; set; }

    /// <summary>Daily | Weekly | Monthly (see TaskRecurrenceTypes).</summary>
    public string RecurrenceType { get; set; } = null!;

    /// <summary>ISO weekdays "1".."7" (1 = Monday), comma separated.</summary>
    public string? DaysOfWeek { get; set; }

    /// <summary>1..31, used by Monthly recurrence.</summary>
    public int? DayOfMonth { get; set; }

    /// <summary>The date the series was created from (the first occurrence's date).</summary>
    public DateOnly StartDate { get; set; }

    /// <summary>
    /// Cached next date, refreshed whenever an occurrence is generated,
    /// edited or resumed. Purely informational — generation never trusts it
    /// blindly, it always recalculates from the rule.
    /// </summary>
    public DateOnly? NextOccurrenceDate { get; set; }

    /// <summary>Preferred clock time. NULL for non-time-based series.</summary>
    public TimeOnly? DueTime { get; set; }

    public bool IsTimeBased { get; set; }

    /// <summary>false after "Stop Recurrence". History is kept.</summary>
    public bool IsActive { get; set; }

    // ---------------- ownership ----------------

    public int? GroupId { get; set; }

    public int? AssignedTo { get; set; }

    public int CreatedBy { get; set; }

    // ---------------- template (applies to future occurrences) ----------------

    public string Title { get; set; } = null!;

    public string? Description { get; set; }

    public decimal? Latitude { get; set; }

    public decimal? Longitude { get; set; }

    public int GeofenceRadiusMeters { get; set; }

    public bool GeofenceEnabled { get; set; }

    // ---------------- audit ----------------

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public DateTime? StoppedAt { get; set; }

    public int? StoppedBy { get; set; }

    // No inverse navigation on Group / CreatedBy on purpose: adding a
    // collection to GroupsUser or User would change how EF configures
    // those entities and is not needed by this feature.
    public virtual GroupsUser? Group { get; set; }

    public virtual User? CreatedByNavigation { get; set; }

    public virtual ICollection<Task> Tasks { get; set; } = new List<Task>();
}

/// <summary>The only three recurrence types the API accepts.</summary>
public static class TaskRecurrenceTypes
{
    public const string Daily = "Daily";

    public const string Weekly = "Weekly";

    public const string Monthly = "Monthly";
}
