using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Services;

// ============================================================
// TASK ATTACHMENT ACCESS
// ------------------------------------------------------------
// The single place that answers "may this user do this to this
// task's attachments?". Every endpoint in TaskAttachmentsController
// calls in here; the controller itself never decides permissions.
//
// WHY A SEPARATE SERVICE
// Group membership in this codebase is not one predicate:
//   * the creator of a group is always allowed, even without a
//     GroupMembers row;
//   * temporary members lose access the instant their 24h window
//     ends, even before the sweeper deletes the row.
// That logic already exists in ManagmentController.AccessibleGroupIds
// and TemporaryMembers.WhereLive. Re-implementing it in a new
// controller is how one endpoint ends up more permissive than
// another, so it lives here once and is reused by all five actions.
//
// AUTHORIZATION MODEL (from the feature spec)
//
//   Operation   Personal task      Group task
//   ---------   -------------      ----------------
//   Upload      task owner         live group member, or the group creator
//   View        task owner         live group member, or the group creator
//   Download    task owner         live group member, or the group creator
//   Delete      original uploader  original uploader
//
// "Task owner" for a personal task is its creator. A personal
// task that the creator assigned to a contact is still the
// creator's task: assigning work does not hand over the files.
//
// Group administrators get NO special power to delete someone
// else's attachment. The spec is explicit about that, and it is
// also the safer default.
// ============================================================

public enum AttachmentAccess
{
    /// <summary>The user is not allowed to touch this task.</summary>
    None,
    /// <summary>The user may read attachments (owner or live group member).</summary>
    Read,
    /// <summary>Read plus upload — every reader may also upload.</summary>
    Upload,
    /// <summary>Read/upload plus the right to delete THIS attachment (original uploader).</summary>
    Delete
}

public sealed class TaskAttachmentAccess
{
    private readonly TodoSmartAlertsContext _context;
    private readonly TaskVisibilityAccess _visibility;

    public TaskAttachmentAccess(TodoSmartAlertsContext context, TaskVisibilityAccess visibility)
    {
        _context = context;
        _visibility = visibility;
    }

    /// <summary>
    /// What may this user do with attachments of this task?
    ///
    /// Never throws for "not allowed" — it returns AttachmentAccess.None so
    /// the caller can decide between 403 (task exists but is not yours) and
    /// 404 (task does not exist). Callers must distinguish the two, because
    /// leaking existence of other people's tasks is itself a small bug.
    /// </summary>
    public async Task<AttachmentAccess> ForTaskAsync(
        int taskId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        var task = await _context.Tasks
            .AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.Id, t.GroupId, t.CreatedBy, t.Visibility })
            .FirstOrDefaultAsync(cancellationToken);

        if (task == null)
        {
            return AttachmentAccess.None;
        }

        if (task.GroupId == null)
        {
            // PERSONAL TASK — its creator, or (view-only) anyone the
            // task's Visibility widens access to.
            if (task.CreatedBy == userId)
            {
                return AttachmentAccess.Upload;
            }

            return await _visibility.CanViewTaskAsync(
                task.Id, task.CreatedBy, task.GroupId, task.Visibility, userId, cancellationToken)
                ? AttachmentAccess.Read
                : AttachmentAccess.None;
        }

        // GROUP TASK — the group's creator or a currently live member.
        //
        // The creator checked here is the GROUP's creator (GroupsUsers.CreatedBy),
        // not the task's creator (Tasks.CreatedBy). Those are different people
        // whenever one member creates a task inside somebody else's group.
        // Using the task creator was a bug: the real group creator lost access
        // to a task they did not personally create, which is exactly the
        // opposite of what the feature spec says.
        var groupCreatedBy = await _context.GroupsUsers
            .AsNoTracking()
            .Where(g => g.Id == task.GroupId.Value)
            .Select(g => (int?)g.CreatedBy)
            .FirstOrDefaultAsync(cancellationToken);

        // A group whose row has gone missing has no creator to fall back on;
        // in that case only live GroupMembers rows grant access.
        var canRead = await IsLiveGroupParticipantAsync(
            task.GroupId.Value,
            groupCreatedBy ?? -1,
            userId,
            cancellationToken);

        if (canRead)
        {
            return AttachmentAccess.Upload;
        }

        // Floor access failed — view-only (never Upload) if Visibility
        // widens it to this user.
        return await _visibility.CanViewTaskAsync(
            task.Id, task.CreatedBy, task.GroupId, task.Visibility, userId, cancellationToken)
            ? AttachmentAccess.Read
            : AttachmentAccess.None;
    }

    /// <summary>
    /// The permission for one specific attachment row. Same as the task
    /// permission, except Delete additionally requires being the uploader.
    /// </summary>
    public async Task<AttachmentAccess> ForAttachmentAsync(
        TaskAttachment attachment,
        int userId,
        CancellationToken cancellationToken = default)
    {
        var taskAccess = await ForTaskAsync(attachment.TaskId, userId, cancellationToken);

        if (taskAccess == AttachmentAccess.None)
        {
            // Deliberately None, not Delete: a user who has lost access to the
            // task (e.g. removed from the group) must not keep the ability to
            // delete their old attachments either.
            return AttachmentAccess.None;
        }

        return attachment.UploadedBy == userId ? AttachmentAccess.Delete : taskAccess;
    }

    /// <summary>
    /// Is this user the creator of the group, or a member whose membership is
    /// still live? Mirrors ManagmentController.AccessibleGroupIds so both
    /// features agree on what membership means.
    /// </summary>
    private async Task<bool> IsLiveGroupParticipantAsync(
        int groupId,
        int groupCreatedBy,
        int userId,
        CancellationToken cancellationToken)
    {
        if (groupCreatedBy == userId)
        {
            return true;
        }

        var nowPkt = AppClock.Now;

        return await _context.GroupMembers
            .AsNoTracking()
            .Where(m => m.GroupId == groupId && m.UserId == userId)
            .WhereLive(nowPkt)
            .AnyAsync(cancellationToken);
    }
}
