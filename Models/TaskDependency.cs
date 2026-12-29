using System;

namespace TODOLISTAPI.Models;

/// <summary>
/// TASK DEPENDENCY (Task 4 — Task Dependencies Management)
///
/// TaskId           = the DEPENDENT task (the one waiting)
/// DependsOnTaskId  = the PREREQUISITE task (must be Done first)
///
/// TaskId = 10, DependsOnTaskId = 5  means
/// "Task 10 cannot be completed until Task 5 is Done".
///
/// Blocked is NOT stored here — it is calculated from these rows
/// on every read by Services/TaskDependencyService.cs.
/// </summary>
public partial class TaskDependency
{
    public int Id { get; set; }

    /// <summary>The dependent task — the one that is waiting.</summary>
    public int TaskId { get; set; }

    /// <summary>The prerequisite task — must be Done first.</summary>
    public int DependsOnTaskId { get; set; }

    /// <summary>User who created this dependency.</summary>
    public int CreatedBy { get; set; }

    /// <summary>Server local time, matching Tasks.CreatedAt.</summary>
    public DateTime CreatedAt { get; set; }

    public virtual Task Task { get; set; } = null!;

    public virtual Task PrerequisiteTask { get; set; } = null!;

    public virtual User CreatedByNavigation { get; set; } = null!;
}