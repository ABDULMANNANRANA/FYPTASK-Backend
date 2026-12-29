using System;
using System.Collections.Generic;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Models;

/// <summary>
/// ============================================================
/// GROUP ATTENDANCE SESSION
/// ============================================================
/// One scheduled attendance session for ONE existing group
/// (GroupsUser). This entity is deliberately separate from Tasks:
/// attendance is not a to-do item, it must never appear in task
/// dashboards/history, and it must not be affected by task expiry,
/// recurrence or dependency rules. Group/user relationships are
/// reused, never duplicated.
///
/// SCHEDULE REPRESENTATION (two views of the same window, kept in
/// sync by AttendanceService on every create/update):
///   * AttendanceDate + StartTime + EndTime — local wall-clock
///     values, exactly like Tasks.DueDate/DueTime. The client
///     displays these verbatim, so no timezone conversion can shift
///     "10:00 AM" to "03:00 AM".
///   * StartAtUtc / EndAtUtc — the same window as UTC instants,
///     computed from the client's UTC offset at create time (falling
///     back to the server offset). ALL server-side comparisons
///     (check-in window, late/early decisions, finalisation) use
///     these, against AppClock.Now. Mixing wall-clock and UTC in
///     one comparison is the classic attendance bug; there is one
///     place that converts (AttendanceService.ToPktWindow).
///
/// STATUS (stored, lifecycle only — per-member outcomes live on
/// AttendanceRecord.AttendanceStatus):
///   Scheduled -> Completed (finalised after EndAtUtc)
///   Scheduled -> Cancelled (administrator action)
/// "Active" is never stored: it is derived from the window
/// (now >= StartAtUtc && now < EndAtUtc) wherever it is displayed.
///
/// APPROACHING NOTIFICATION: StartNotifiedAt is the idempotency
/// guard for the "starting soon" notification, claimed with a
/// conditional update exactly like GroupArrivalService does for
/// ArrivalNotified, so the background sweeper can never double-send.
/// ============================================================
public partial class AttendanceSession
{
    public int Id { get; set; }

    /// <summary>FK -> GroupsUser. Attendance exists only inside a group.</summary>
    public int GroupId { get; set; }

    /// <summary>FK -> Users. The supervisor/admin who created the session.</summary>
    public int CreatedBy { get; set; }

    public string Title { get; set; } = null!;

    public string LocationName { get; set; } = null!;

    public decimal Latitude { get; set; }

    public decimal Longitude { get; set; }

    /// <summary>Geofence radius in metres. API allows 100 / 200 / 300 / 500.</summary>
    public int RadiusMeters { get; set; }

    /// <summary>Local calendar date of the session (wall-clock, like Tasks.DueDate).</summary>
    public DateOnly AttendanceDate { get; set; }

    /// <summary>Local start time (wall-clock, like Tasks.DueTime).</summary>
    public TimeOnly StartTime { get; set; }

    /// <summary>Local end time (wall-clock). Must be after StartTime (same date).</summary>
    public TimeOnly EndTime { get; set; }

    /// <summary>UTC instant of AttendanceDate+StartTime. Server comparisons use this.</summary>
    public DateTime StartAtUtc { get; set; }

    /// <summary>UTC instant of AttendanceDate+EndTime. Server comparisons use this.</summary>
    public DateTime EndAtUtc { get; set; }

    /// <summary>
    /// Minutes after StartTime within which a check-in still counts as
    /// on time. Check-in strictly after StartAtUtc + this value is Late.
    /// </summary>
    public int LateGraceMinutes { get; set; }

    /// <summary>
    /// Minutes before EndTime within which a check-out still counts as
    /// staying to the end. Check-out strictly before EndAtUtc - this
    /// value sets LeftEarly.
    /// </summary>
    public int EarlyDepartureGraceMinutes { get; set; }

    /// <summary>Scheduled | Completed | Cancelled (see AttendanceStatuses).</summary>
    public string Status { get; set; } = null!;

    /// <summary>Set once the "starting soon" notification has been sent (idempotency guard).</summary>
    public DateTime? StartNotifiedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public virtual GroupsUser Group { get; set; } = null!;

    public virtual User CreatedByNavigation { get; set; } = null!;

    public virtual ICollection<AttendanceRecord> Records { get; set; } = new List<AttendanceRecord>();

    public virtual ICollection<Notification> Notifications { get; set; } = new List<Notification>();
}

/// <summary>Status strings stored on AttendanceSession.Status.</summary>
public static class AttendanceSessionStatuses
{
    public const string Scheduled = "Scheduled";
    public const string Completed = "Completed";
    public const string Cancelled = "Cancelled";
}
