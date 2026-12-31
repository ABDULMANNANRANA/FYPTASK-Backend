using System;
using System.Collections.Generic;

namespace TODOLISTAPI.Models;

public partial class Task
{
    public int Id { get; set; }

    public string Title { get; set; } = null!;

    public string? Description { get; set; }

    public bool IsTimeBased { get; set; }

    public DateOnly? DueDate { get; set; }

    public TimeOnly? DueTime { get; set; }

    public int? GroupId { get; set; }

    public int CreatedBy { get; set; }

    public int? AssignedTo { get; set; }

    public string Status { get; set; } = null!;

    /// <summary>
    /// ============================================================
    /// TASK PRIORITY  (per task, personal AND group)
    /// ============================================================
    /// Low | Medium | High. See <see cref="TaskPriorityOptions"/>.
    ///
    /// This is NOT the same thing as TaskPreference.Priority:
    ///   * TaskPreference.Priority = one user's default value, private.
    ///   * Task.Priority           = this task's own urgency, visible to
    ///                               every member who can see the task
    ///                               (group dashboard badge + High first).
    ///
    /// Existing rows get 'Medium' from the column default, so no
    /// behaviour changes for tasks created before this feature.
    /// Column added by database/TaskPriority.sql (no migration).
    /// ============================================================
    public string Priority { get; set; } = TaskPriorityOptions.Medium;

    /// <summary>
    /// ============================================================
    /// TASK VISIBILITY  (Custom Task Privacy & Visibility Management)
    /// ============================================================
    /// Everyone | MyGroups | Selected. See <see cref="TaskVisibilityOptions"/>.
    ///
    /// This is a pure WIDENING on top of every existing access rule
    /// (creator / assignee / group-member floor access never changes).
    /// "Selected" with zero <see cref="VisibilityUsers"/> rows is the
    /// default and is indistinguishable from the feature not existing
    /// at all — so every row created before this feature shipped keeps
    /// behaving exactly as it did before, via the column default.
    ///
    /// Scope is direct-access only: this never changes which tasks
    /// appear in anyone's Personal/Group/History/Dashboard/Report
    /// lists — those queries are untouched. It only widens who may
    /// open a task by its id, plus its comments (view only) and
    /// attachments (view only). See Services/TaskVisibilityAccess.cs.
    /// ============================================================
    public string Visibility { get; set; } = TaskVisibilityOptions.Selected;

    // The "Selected People" audience. Only consulted when
    // Visibility == Selected; otherwise simply ignored (not cleared),
    // so switching back to Selected People later remembers nothing
    // stale — the edit endpoint always replaces this set explicitly.
    public virtual ICollection<TaskVisibilityUser> VisibilityUsers { get; set; } = new List<TaskVisibilityUser>();

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public decimal? Latitude { get; set; }

    public decimal? Longitude { get; set; }

    public int GeofenceRadiusMeters { get; set; }

    public bool GeofenceEnabled { get; set; }

    public bool IsGroupArrival { get; set; }

    public string? GroupArrivalStatus { get; set; }

    public string? DestinationName { get; set; }

    public string? DestinationAddress { get; set; }

    public bool ArrivalNotified { get; set; }

    public DateTime? ArrivalNotifiedAt { get; set; }

    /// <summary>
    /// ============================================================
    /// GROUP ARRIVAL — BUILDING / FLOOR / DESTINATION STAGES
    /// ============================================================
    /// Three independent, optional stages layered on top of the
    /// existing monitoring radius (Latitude/Longitude/
    /// GeofenceRadiusMeters above, which keeps meaning exactly what
    /// it always has — "the monitoring radius" — and is never
    /// touched by this block).
    ///
    /// Null Building/Destination coordinates mean "not configured
    /// for this task" — every arrival task created before this
    /// feature existed has null here, so stages 2-4 are simply
    /// inert for it and it behaves exactly as it did before.
    /// See Services/GroupArrivalService.cs's EvaluateStages.
    /// ============================================================
    public decimal? BuildingLatitude { get; set; }

    public decimal? BuildingLongitude { get; set; }

    public int BuildingGeofenceRadiusMeters { get; set; }

    /// <summary>
    /// Reference altitude for floor estimation, latched once (never
    /// overwritten) from the first trusted altitude reading taken
    /// while a required member is inside the building geofence. Null
    /// until then, or forever on a device/task where no trustworthy
    /// altitude reading ever arrives — floor estimation simply stays
    /// "Floor Unknown" in that case, never a hard failure.
    /// </summary>
    public decimal? BuildingAltitudeMeters { get; set; }

    public decimal? DestinationLatitude { get; set; }

    public decimal? DestinationLongitude { get; set; }

    public int DestinationGeofenceRadiusMeters { get; set; }

    /// <summary>
    /// Second, independent idempotency latch — mirrors ArrivalNotified
    /// above exactly, but for "all required members reached the
    /// destination geofence" rather than "all required members
    /// entered the monitoring radius". Never reuses ArrivalNotified.
    /// </summary>
    public bool DestinationArrivalNotified { get; set; }

    public DateTime? DestinationArrivalNotifiedAt { get; set; }

    /// <summary>
    /// Plain creator-entered label (e.g. "First Floor") — explicitly
    /// user-reported, never treated as sensor-verified. Shown next to
    /// the (separately computed, best-effort) estimated floor so the
    /// director can compare the two.
    /// </summary>
    public string? FloorLabel { get; set; }

    public int? RecurrenceSeriesId { get; set; }

    public DateOnly? OccurrenceDate { get; set; }

    public virtual TaskRecurrence? RecurrenceSeries { get; set; }

    // Images and PDFs attached to this task (personal or group — the
    // task's GroupId decides which). One shared table, see
    // Models/TaskAttachment.cs.
    public virtual ICollection<TaskAttachment> Attachments { get; set; } = new List<TaskAttachment>();

    public virtual User? AssignedToNavigation { get; set; }

    public virtual User CreatedByNavigation { get; set; } = null!;


    public virtual ICollection<ForwardedTask> ForwardedTasks { get; set; } = new List<ForwardedTask>();
    public virtual ICollection<TaskComment> Comments { get; set; } = new List<TaskComment>();
    public virtual GroupsUser? Group { get; set; }

    public virtual ICollection<Notification> Notifications { get; set; } = new List<Notification>();

    public virtual ICollection<TaskRequiredMember> RequiredMembers { get; set; } = new List<TaskRequiredMember>();

    public virtual ICollection<SnoozeLog> SnoozeLogs { get; set; } = new List<SnoozeLog>();

    public virtual ICollection<TaskMention> TaskMentions { get; set; } = new List<TaskMention>();

    public virtual ICollection<TaskResponse> TaskResponses { get; set; } = new List<TaskResponse>();

    // Task 4: prerequisite edges where THIS task is the dependent
    // (the waiting task). The reverse edges (tasks waiting for
    // this one) are reached through TaskDependencies.DependsOnTaskId.
    // "Blocked" is never stored on the task — it is calculated
    // from these rows by TaskDependencyService.
    public virtual ICollection<TaskDependency> Dependencies { get; set; } = new List<TaskDependency>();
}
/// <summary>
/// Allowed Task.Priority values + helpers.
///
/// Kept in one place so the API, the dashboards and the mobile client
/// all agree on the same three strings and on the sort order
/// (High first, then Medium, then Low).
/// </summary>
public static class TaskPriorityOptions
{
    public const string Low = "Low";
    public const string Medium = "Medium";
    public const string High = "High";

    /// <summary>Display order used by dropdowns / selectors.</summary>
    public static readonly string[] All = { Low, Medium, High };

    /// <summary>
    /// Case-insensitive, trimmed match against <see cref="All"/>.
    /// Blank / null means "not provided" and yields Medium.
    /// Returns false only when a non-blank value is not allowed.
    /// </summary>
    public static bool TryNormalize(string? value, out string normalized)
    {
        normalized = Medium;

        if (string.IsNullOrWhiteSpace(value)) return true;

        var trimmed = value.Trim();

        foreach (var allowed in All)
        {
            if (string.Equals(allowed, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                normalized = allowed;

                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Sort weight: High = 3, Medium = 2, Low = 1 (anything else = 1).
    /// Use it in the API response payload; SQL ordering is done with an
    /// inline CASE in the query so EF can translate it.
    /// </summary>
    public static int Weight(string? value)
    {
        if (string.Equals(value, High, StringComparison.OrdinalIgnoreCase)) return 3;

        if (string.Equals(value, Medium, StringComparison.OrdinalIgnoreCase)) return 2;

        return 1;
    }
}

/// <summary>
/// Allowed Task.Visibility values + helpers. Mirrors TaskPriorityOptions
/// exactly, so the API and the mobile client agree on the same three
/// strings. See Services/TaskVisibilityAccess.cs for what each one means.
/// </summary>
public static class TaskVisibilityOptions
{
    public const string Everyone = "Everyone";
    public const string MyGroups = "MyGroups";
    public const string Selected = "Selected";

    /// <summary>Display order used by selectors.</summary>
    public static readonly string[] All = { Everyone, MyGroups, Selected };

    /// <summary>
    /// Case-insensitive, trimmed match against <see cref="All"/>.
    /// Blank / null means "not provided" and yields Selected — the
    /// backward-compatible, zero-widening default. Returns false only
    /// when a non-blank value is not allowed.
    /// </summary>
    public static bool TryNormalize(string? value, out string normalized)
    {
        normalized = Selected;

        if (string.IsNullOrWhiteSpace(value)) return true;

        var trimmed = value.Trim();

        foreach (var allowed in All)
        {
            if (string.Equals(allowed, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                normalized = allowed;

                return true;
            }
        }

        return false;
    }
}
