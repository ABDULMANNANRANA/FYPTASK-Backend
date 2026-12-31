using System;

namespace TODOLISTAPI.Models;

/// <summary>
/// One row = one person explicitly granted access to a task whose
/// Visibility is "Selected". Only consulted by
/// Services/TaskVisibilityAccess.cs when Task.Visibility == Selected;
/// rows left over from an earlier mode are harmless but the edit
/// endpoint always replaces the whole set on every save, so none
/// linger silently.
///
/// Deliberately minimal — no AddedBy column. The task owner is always
/// Task.CreatedBy, so a second "who added this" FK into Users would be
/// redundant and would add a second cascade path to reason about for
/// no real benefit (see GroupMember.cs's own note on the same point).
/// </summary>
public partial class TaskVisibilityUser
{
    public int Id { get; set; }

    public int TaskId { get; set; }

    public int SelectedUserId { get; set; }

    public DateTime AddedAt { get; set; }

    public virtual Task Task { get; set; } = null!;

    public virtual User SelectedUser { get; set; } = null!;
}
