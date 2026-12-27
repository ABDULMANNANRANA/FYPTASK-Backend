using System;
using System.Collections.Generic;

namespace TODOLISTAPI.Models;

// ============================================================
// NEAREST-MEMBER TASK ASSIGNMENT — PROCESS (Feature 8)
// ------------------------------------------------------------
// One row per nearest-member assignment workflow on a group task.
// A process owns the sequential offer queue: exactly ONE active
// process can exist per task (filtered unique index
// UX_TaskAssignmentProcesses_ActiveTask), and it offers the task
// to ONE member at a time — never to the whole group.
//
// Statuses (ProcessStatus):
//   Pending   -> offers are being sent one by one
//   Assigned  -> a member accepted; the task now has an assignee
//   Exhausted -> every eligible member declined/timed out
//   Cancelled -> stopped early (restart, manual assign, task
//                edited/deleted/completed, destination changed)
//
// GroupId is a plain indexed column (no FK): the process already
// cascades with its Task (FK_TaskAssignmentProcesses_Task), and a
// second cascading FK to GroupsUser would create multiple cascade
// paths in SQL Server (GroupsUser -> Tasks -> Process AND
// GroupsUser -> Process). The task's own FK keeps the group link
// authoritative.
// ============================================================
public partial class TaskAssignmentProcess
{
    public int Id { get; set; }

    public int TaskId { get; set; }

    public int GroupId { get; set; }

    /// <summary>Who started the process (task creator or group admin).</summary>
    public int CreatedBy { get; set; }

    public string ProcessStatus { get; set; } = null!;

    /// <summary>The member currently holding the offer (null once finished).</summary>
    public int? CurrentMemberUserId { get; set; }

    /// <summary>The currently pending request row (used as an optimistic-claim token).</summary>
    public int? CurrentRequestId { get; set; }

    /// <summary>Per-process response window in minutes (configurable; default from appsettings).</summary>
    public int ResponseTimeoutMinutes { get; set; }

    /// <summary>How many offers have been sent so far (SequenceNumber of the last offer).</summary>
    public int OffersSent { get; set; }

    public DateTime StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    /// <summary>Human-readable reason when Cancelled / Exhausted (audit trail for the admin).</summary>
    public string? CancelReason { get; set; }

    public virtual Models.Task Task { get; set; } = null!;

    public virtual ICollection<TaskAssignmentRequest> Requests { get; set; } = new List<TaskAssignmentRequest>();
}