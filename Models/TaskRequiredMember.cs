using System;

namespace TODOLISTAPI.Models;

// ============================================================
// TASK REQUIRED MEMBER  —  one row per member whose arrival is
// required before the group-arrival alert fires.
//
// This is the join between a location-based group task and the
// specific members who must physically arrive. It is deliberately
// separate from GroupMembers: that table says who is IN the group,
// this one says who must TURN UP for this particular task.
//
// LATITUDE / LONGITUDE ARE NOT HISTORY
// Only the member's MOST RECENT reported position is kept, in
// place, overwritten on each update. No breadcrumb trail is
// stored — that is a privacy and sizing decision, not an
// oversight. See GroupArrivalService.RecordLocationAsync.
// ============================================================
public partial class TaskRequiredMember
{
    public int Id { get; set; }

    public int TaskId { get; set; }

    public int UserId { get; set; }

    /// <summary>
    /// True only while the member is currently inside the geofence.
    ///
    /// This is recomputed on EVERY location update, including
    /// "still inside". If a member leaves before the final alert is
    /// sent it flips back to false, and the task returns to
    /// WaitingForMembers — the behaviour required by scenario 7.
    /// </summary>
    public bool HasArrived { get; set; }

    public bool LeftLocation { get; set; }

    /// <summary>
    /// When this member was FIRST marked arrived in the current
    /// activation. Cleared by reset-arrival. Used for display only.
    /// </summary>
    public DateTime? ArrivedAt { get; set; }

    public decimal? LastLatitude { get; set; }

    public decimal? LastLongitude { get; set; }

    public decimal? LastAccuracyMeters { get; set; }

    /// <summary>
    /// Last time this member reported a position. Used by the
    /// frontend to show "last seen 2 min ago" and to spot a member
    /// whose app has stopped sending updates.
    /// </summary>
    public DateTime? LastLocationAt { get; set; }

    /// <summary>
    /// Distance in metres between the last reported position and the
    /// destination. Stored so the API can return it without
    /// recomputing for every row on every poll.
    /// </summary>
    public double? LastDistanceMeters { get; set; }

    // ------------------------------------------------------------
    // Building / destination stages (independent of HasArrived
    // above, which stays the monitoring-radius flag exactly as
    // before). Null/false/0 for every task that doesn't configure
    // these stages. See GroupArrivalService.EvaluateStages.
    // ------------------------------------------------------------

    /// <summary>Sticky — set once true, never flips back (status only, no notification tied to it).</summary>
    public bool HasReachedBuilding { get; set; }

    public DateTime? BuildingReachedAt { get; set; }

    /// <summary>Sticky — set once true, never flips back. Requires DestinationConsecutiveInsideCount readings first.</summary>
    public bool HasReachedDestination { get; set; }

    public DateTime? DestinationArrivedAt { get; set; }

    /// <summary>
    /// Consecutive "inside the destination geofence" readings so far.
    /// Resets to 0 the instant a reading falls outside. Flips
    /// HasReachedDestination once it reaches
    /// GroupArrival.DestinationConsecutiveReadingsRequired — the
    /// false-positive guard the monitoring radius doesn't need
    /// (that one is a single reading, by design, unchanged).
    /// </summary>
    public int DestinationConsecutiveInsideCount { get; set; }

    /// <summary>
    /// Most recent altitude reading, if the device/library provided
    /// one. Never required — floor estimation degrades to
    /// "Floor Unknown" when this or its accuracy is missing/unreliable.
    /// </summary>
    public double? LastAltitudeMeters { get; set; }

    public double? LastAltitudeAccuracyMeters { get; set; }

    public virtual Task Task { get; set; } = null!;

    public virtual User User { get; set; } = null!;
}
