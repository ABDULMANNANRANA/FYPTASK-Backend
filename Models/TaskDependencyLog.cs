using System;

namespace TODOLISTAPI.Models;

/// <summary>
/// TASK DEPENDENCY HISTORY (Task 4 — Task Dependencies)
///
/// Log of dependency links removed AUTOMATICALLY by the system:
/// the link disappears from the dashboard (the dependent task is
/// free again) but the story stays in the task's history.
///
/// Action = "AutoRemovedOnExpiry" — the prerequisite expired.
/// An expired task can never become Done again, so keeping the
/// link would block the dependent task forever. TaskExpiryService
/// removes the link and writes a row here.
/// </summary>
public partial class TaskDependencyLog
{
    public int Id { get; set; }

    /// <summary>The dependent task the link belonged to.</summary>
    public int TaskId { get; set; }

    /// <summary>The prerequisite task the link pointed at.</summary>
    public int DependsOnTaskId { get; set; }

    /// <summary>Title of the prerequisite, copied at removal time.</summary>
    public string PrerequisiteTitle { get; set; } = string.Empty;

    /// <summary>Status the prerequisite had when the link was removed.</summary>
    public string? PrerequisiteStatus { get; set; }

    /// <summary>e.g. "AutoRemovedOnExpiry".</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Human readable explanation shown in the app.</summary>
    public string? Reason { get; set; }

    /// <summary>Who originally created the link (kept for context).</summary>
    public int? CreatedBy { get; set; }

    /// <summary>Server local time, matching Tasks.CreatedAt.</summary>
    public DateTime CreatedAt { get; set; }
}