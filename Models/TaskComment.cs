using System;
using System.Collections.Generic;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Models;

/// <summary>
/// ============================================================
/// TASK COMMENT
/// ============================================================
///
/// One row per comment written on a task. A single table serves
/// BOTH personal and group tasks — the kind of task is decided by
/// Tasks.GroupId (NULL = personal, NOT NULL = group), exactly like
/// TaskAttachments. Nothing about the task is duplicated here —
/// only TaskId — and permissions are always resolved by reading
/// the task through that foreign key (see TaskController's comment
/// actions and CanAccessTaskCommentsAsync).
///
/// RELATIONSHIPS
///   TaskId     -> Tasks.Id  ON DELETE CASCADE
///                 (deleting a task removes its comments with it)
///   UserId     -> Users.Id  ON DELETE NO ACTION
///                 (Users are never hard-deleted in this schema;
///                  NO ACTION keeps SQL Server's cascade paths
///                  unambiguous — same choice as TaskAttachments)
///
/// TIMESTAMPS
///   CreatedAt / UpdatedAt are server local time (AppClock.Now),
///   matching Tasks.CreatedAt / Notifications.SentAt, with the
///   column default (getdate()) as a safety net for rows written
///   outside EF. UpdatedAt stays NULL until the comment is edited.
///
/// CommentText is capped at 2000 characters in the API (and in the
/// column type), after trimming. Unicode is enabled so comments in
/// any script / with emoji survive a round-trip.
/// ============================================================
public partial class TaskComment
{
    public int Id { get; set; }

    public int TaskId { get; set; }

    /// <summary>User id of the comment's author. Only this user may edit or delete the row.</summary>
    public int UserId { get; set; }

    /// <summary>The comment body, trimmed, 1-2000 characters.</summary>
    public string CommentText { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public virtual Task Task { get; set; } = null!;

    public virtual User User { get; set; } = null!;
}
