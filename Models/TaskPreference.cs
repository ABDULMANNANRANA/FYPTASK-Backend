using System;

namespace TODOLISTAPI.Models;

/// <summary>
/// ============================================================
/// TASK PREFERENCES  (Settings -> Preferences -> Task Preferences)
/// ============================================================
/// Stores the *default* task settings a single user picked:
///
///   Priority        -> Low / Medium / High   (default priority
///                      pre-selected when the user opens Add Task)
///   ReminderEnabled -> true / false          (should a new task
///                      created by this user start with a reminder)
///   TaskType        -> Personal / Group      (which add-task flow
///                      the user usually uses)
///
/// SCOPE
/// -----
/// One row belongs to exactly ONE user. The controller always filters
/// by the UserId taken from the JWT, never by an id sent by the
/// client, so a member can never read or change somebody else's
/// preferences. These preferences do NOT change any group data —
/// they are only a per-user default used to pre-fill the Add Task
/// form.
///
/// HISTORY
/// -------
/// Every Save inserts a NEW row and flips the previous row to
/// IsActive = 0. That gives us two things at once:
///   * exactly ONE active row per user  -> the current default
///   * the full ordered history         -> the "Saved Preferences"
///                                         list in the UI
///     e.g.  1. High   - Reminder ON  - Group
///           2. Medium - Reminder OFF - Personal
///
/// The table is created by database/TaskPreferences.sql (basic
/// script, no EF migration needed).
/// ============================================================
public partial class TaskPreference
{
    public int Id { get; set; }

    /// <summary>FK -> Users.Id. Owner of this preference set (from the JWT).</summary>
    public int UserId { get; set; }

    /// <summary>Low | Medium | High. See <see cref="TaskPreferenceOptions"/>.</summary>
    public string Priority { get; set; } = TaskPreferenceOptions.Medium;

    /// <summary>True when a new task should start with its reminder enabled.</summary>
    public bool ReminderEnabled { get; set; }

    /// <summary>Personal | Group. See <see cref="TaskPreferenceOptions"/>.</summary>
    public string TaskType { get; set; } = TaskPreferenceOptions.Personal;

    /// <summary>
    /// True for the newest saved row of this user (the one used as the
    /// default). Exactly one row per user should be true.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>UTC timestamp of the save. Newest row is shown first.</summary>
    public DateTime CreatedAt { get; set; }

    public virtual User User { get; set; } = null!;
}

/// <summary>
/// Allowed values + normalisation helpers for TaskPreference.
/// Kept in one place so the API never stores an unexpected string
/// (e.g. "high " or "HIGH" from an old client build).
/// </summary>
public static class TaskPreferenceOptions
{
    public const string Low = "Low";
    public const string Medium = "Medium";
    public const string High = "High";

    public const string Personal = "Personal";
    public const string Group = "Group";

    /// <summary>Display / dropdown order.</summary>
    public static readonly string[] Priorities = { Low, Medium, High };

    /// <summary>Display / radio order.</summary>
    public static readonly string[] TaskTypes = { Personal, Group };

    /// <summary>
    /// Case-insensitive, trimmed match against Priorities.
    /// Blank / null means "not provided" and yields Medium.
    /// Returns false only when a non-blank value is not allowed.
    /// </summary>
    public static bool TryNormalizePriority(string? value, out string normalized)
    {
        normalized = Medium;

        if (string.IsNullOrWhiteSpace(value)) return true;

        var trimmed = value.Trim();

        foreach (var allowed in Priorities)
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
    /// Case-insensitive, trimmed match against TaskTypes.
    /// Blank / null means "not provided" and yields Personal.
    /// Returns false only when a non-blank value is not allowed.
    /// </summary>
    public static bool TryNormalizeTaskType(string? value, out string normalized)
    {
        normalized = Personal;

        if (string.IsNullOrWhiteSpace(value)) return true;

        var trimmed = value.Trim();

        foreach (var allowed in TaskTypes)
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
