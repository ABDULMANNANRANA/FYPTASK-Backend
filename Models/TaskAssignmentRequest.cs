using System;

namespace TODOLISTAPI.Models;

// ============================================================
// NEAREST-MEMBER TASK ASSIGNMENT — REQUEST (Feature 8)
// ------------------------------------------------------------
// ONE row per private offer of a group task to ONE member.
// This is the row the selected member sees and responds to;
// nobody else's app ever receives it.
//
// Statuses (RequestStatus):
//   Pending   -> waiting for the member's response
//   Accepted  -> member accepted (becomes the sole assignee)
//   Declined  -> member tapped Decline; next member gets the next offer
//   TimedOut  -> deadline passed without a response (background sweep)
//   Cancelled -> process ended before this offer was answered
//
// Privacy: requests are exposed ONLY to OfferedToUserId (plus the
// task creator / group admin, who may see the process history).
//
// DistanceInMeters is the Haversine distance between the member's
// location at offer time and the task destination. When the member's
// coordinates came from the development-only GPS simulation
// (DevLocationOverrides, see Services/TaskAssignmentService.cs),
// IsSimulatedLocation is true so simulated test data is always
// clearly identifiable.
//
// TaskId mirrors Process.TaskId as a plain indexed column: adding a
// second cascading FK to Tasks would create multiple cascade paths
// (Tasks -> Process -> Request AND Tasks -> Request).
// ============================================================
public partial class TaskAssignmentRequest
{
    public int Id { get; set; }

    public int ProcessId { get; set; }

    public int TaskId { get; set; }

    public int GroupId { get; set; }

    public int OfferedToUserId { get; set; }

    public double DistanceInMeters { get; set; }

    public bool IsSimulatedLocation { get; set; }

    /// <summary>1-based offer order within the process (nearest first).</summary>
    public int SequenceNumber { get; set; }

    public string RequestStatus { get; set; } = null!;

    /// <summary>When the offer was sent (SentAt). Local wall-clock like the rest of the schema.</summary>
    public DateTime OfferedAt { get; set; }

    /// <summary>Persisted so a pending offer survives server restarts; the backend decides expiry.</summary>
    public DateTime ResponseDeadline { get; set; }

    public DateTime? RespondedAt { get; set; }

    public virtual TaskAssignmentProcess Process { get; set; } = null!;
}