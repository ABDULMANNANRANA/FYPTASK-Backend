using System;

namespace TODOLISTAPI.Models;

/// <summary>
/// ============================================================
/// TASK DEPENDENCY  (Task 4 — Task Dependencies Management)
/// ============================================================
///
/// ONE common table for Personal Tasks AND Group Tasks. There is
/// deliberately no second table: whether a dependency is personal
/// or group is decided by the two tasks' GroupId (both NULL =
/// personal, both the same NOT NULL value = that group), exactly
/// like Tasks.TaskAttachments. The API enforces that both tasks
/// always share the same scope, so a personal task can never be
/// linked to a group task (see TaskDependencyService).
///
/// MEANING
///   TaskId            = the DEPENDENT task (the one waiting)
///   DependsOnTaskId   = the PREREQUISITE task (must be Done first)
///
///   TaskId = 10, DependsOnTaskId = 5  means
///   "Task 10 cannot be completed until Task 5 is Done".
///
/// BLOCKED IS *NOT* STORED HERE (or on Tasks)
///   Tasks.Status keeps its real value (Pending / Snoozed / Done /
///   Cancelled / Ignored). "Blocked" is an *effective* state the
///   API calculates from these rows on every read:
///   a task is blocked while any prerequisite is not effectively
///   completed. Storing it would only create a second copy of the
///   truth that every completion/reopen path would have to keep
///   in sync — and the existing code completes/reopens tasks in
///   several places. See Services/TaskDependencyService.cs.
///
/// DELETE BEHAVIOUR
///   TaskId            -> Tasks.Id  ON DELETE CASCADE
///       Deleting a dependent task removes its outgoing edges.
///       (The API layer additionally refuses to delete a task that
///        participates in ANY dependency, with a clear message,
///        so this cascade is only a safety net.)
///   DependsOnTaskId   -> Tasks.Id  ON DELETE RESTRICT (NO ACTION)
///       A prerequisite cannot disappear from under its dependents
///       at the database level either.
///   CreatedBy         -> Users.Id  ON DELETE NO ACTION
///       Users are never hard-deleted in this schema; NO ACTION
///       also avoids multiple cascade paths in SQL Server.
///
/// INTEGRITY (also enforced in the DbContext + migration)
///   * UNIQUE (TaskId, DependsOnTaskId) — no duplicate edges.
///   * CHECK (TaskId <> DependsOnTaskId) — no self-dependency.
///   * Cycle-freedom cannot be a DB constraint; the service
///     checks the whole chain inside a Serializable transaction
///     before every create/replace (see DependencyGraph).
/// ============================================================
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
