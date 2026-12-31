using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Services;

// ============================================================
// TASK VISIBILITY ACCESS  (Custom Task Privacy & Visibility Management)
// ------------------------------------------------------------
// The single place that answers "does this task's Visibility setting
// let this user open it?". This is a pure WIDENING check — every
// caller must OR its result with its own existing floor-access
// predicate (creator / assignee / group-member). Never call this
// standalone and never use it to narrow access that already exists.
//
// Scope is direct-access only (confirmed product decision): this is
// consulted ONLY by the single-task GET endpoint, the task-comments
// view endpoint, and task-attachment access — never by any existing
// list/dashboard/history/report/clash/geofence query, which stays
// completely untouched.
//
//   Everyone -> any authenticated user. No query needed.
//   MyGroups -> the viewer shares at least one group with the TASK
//               OWNER (creator-of-or-live-member-of), regardless of
//               the task's own GroupId — this is about the owner's
//               group footprint, which is what matters for a personal
//               task shared this way.
//   Selected -> the viewer has a TaskVisibilityUsers row for this task.
// ============================================================

public sealed class TaskVisibilityAccess
{
    private readonly TodoSmartAlertsContext _context;

    public TaskVisibilityAccess(TodoSmartAlertsContext context)
    {
        _context = context;
    }

    /// <summary>
    /// Convenience overload for callers already holding the tracked/
    /// projected task.
    /// </summary>
    public Task<bool> CanViewTaskAsync(
        Models.Task task, int viewerId, CancellationToken cancellationToken = default) =>
        CanViewTaskAsync(task.Id, task.CreatedBy, task.GroupId, task.Visibility, viewerId, cancellationToken);

    public async Task<bool> CanViewTaskAsync(
        int taskId,
        int taskOwnerId,
        int? taskGroupId,
        string? visibility,
        int viewerId,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(visibility, TaskVisibilityOptions.Everyone, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(visibility, TaskVisibilityOptions.MyGroups, StringComparison.OrdinalIgnoreCase))
        {
            return await ShareAnyGroupAsync(taskOwnerId, viewerId, cancellationToken);
        }

        if (string.Equals(visibility, TaskVisibilityOptions.Selected, StringComparison.OrdinalIgnoreCase))
        {
            return await _context.TaskVisibilityUsers
                .AsNoTracking()
                .AnyAsync(v => v.TaskId == taskId && v.SelectedUserId == viewerId, cancellationToken);
        }

        // Unrecognized/blank Visibility never widens access.
        return false;
    }

    /// <summary>
    /// Current "Selected People" audience of a task, for the edit
    /// endpoint's add/remove diff. Empty for every other Visibility
    /// mode (rows from an earlier mode are harmless but ignored here —
    /// the edit endpoint always replaces the whole set explicitly).
    /// </summary>
    public async Task<HashSet<int>> GetAudienceAsync(int taskId, CancellationToken cancellationToken = default)
    {
        var ids = await _context.TaskVisibilityUsers
            .AsNoTracking()
            .Where(v => v.TaskId == taskId)
            .Select(v => v.SelectedUserId)
            .ToListAsync(cancellationToken);

        return new HashSet<int>(ids);
    }

    /// <summary>
    /// Does the viewer share at least one group with the task owner —
    /// as creator-of or live-member-of either side? Computed fresh on
    /// every check (not cached/stored), since group membership can
    /// change after the task was created.
    /// </summary>
    private async Task<bool> ShareAnyGroupAsync(int ownerId, int viewerId, CancellationToken cancellationToken)
    {
        if (ownerId == viewerId)
        {
            return true;
        }

        var nowPkt = AppClock.Now;

        var ownerGroupIds = await _context.GroupsUsers
            .Where(g => g.CreatedBy == ownerId)
            .Select(g => g.Id)
            .Union(
                _context.GroupMembers
                    .Where(m => m.UserId == ownerId)
                    .WhereLive(nowPkt)
                    .Select(m => m.GroupId))
            .ToListAsync(cancellationToken);

        if (ownerGroupIds.Count == 0)
        {
            return false;
        }

        return await _context.GroupsUsers
            .Where(g => ownerGroupIds.Contains(g.Id) && g.CreatedBy == viewerId)
            .Select(g => g.Id)
            .Union(
                _context.GroupMembers
                    .Where(m => m.UserId == viewerId && ownerGroupIds.Contains(m.GroupId))
                    .WhereLive(nowPkt)
                    .Select(m => m.GroupId))
            .AnyAsync(cancellationToken);
    }
}
