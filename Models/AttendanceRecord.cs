using System;

namespace TODOLISTAPI.Models;

/// <summary>
/// ============================================================
/// GROUP ATTENDANCE RECORD (one member of one session)
/// ============================================================
/// A record is created for every eligible member when the session
/// is created (the "snapshot" of who was required to attend).
/// That snapshot is what makes the attendance percentage honest:
/// members added later are not retroactively absent, members
/// removed later keep their historical record, and the
/// (AttendanceSessionId, UserId) unique index makes duplicate
/// check-in rows structurally impossible.
///
/// TIMESTAMPS are UTC instants (DateTimeKind.Utc), unlike the
/// wall-clock schedule on the session. CheckIn/CheckOut are the
/// SERVER's receive time — the client sends coordinates only and
/// can never assert a time, exactly like GroupArrivalService.
///
/// STATUS DERIVATION (single source of truth:
/// AttendanceService.DeriveStatus):
///   no check-in, session ended        -> Absent
///   no check-in, session not ended    -> Scheduled (never Absent early)
///   checked in, no check-out, ended   -> Incomplete
///   checked in, no check-out, running -> Present (or Late if IsLate)
///   checked out + IsLate + LeftEarly  -> Late   (primary; LeftEarly flag kept)
///   checked out + IsLate              -> Late
///   checked out + LeftEarly           -> Left Early
///   checked out, neither flag         -> Present
/// "Attended" for percentages = CheckInTime != null
/// (Present / Late / Left Early / Incomplete).
///
/// DEMO GPS: IsDemoCheckIn / IsDemoCheckOut record how each fix was
/// obtained; IsDemoAttendance is their OR, kept denormalised so
/// dashboards can filter "real vs demo" in one predicate. Demo
/// fixes still pass through the identical server-side distance
/// validation — the flag never bypasses it, and the endpoint that
/// accepts them is gated by Attendance:AllowDemoGps (off by
/// default; on only via Development configuration).
///
/// AUTO CHECK-OUT: while checked in, the app posts location
/// updates. ConsecutiveOutsideReadings counts GPS fixes outside
/// the radius; at the threshold (AttendanceService) the record is
/// checked out at FirstOutsideAtUtc — the FIRST outside fix, not
/// the confirmation time — so a fluctuation can neither fabricate
/// an exit nor extend attendance. Reset to zero by any inside fix.
/// ============================================================
public partial class AttendanceRecord
{
    public int Id { get; set; }

    public int AttendanceSessionId { get; set; }

    public int UserId { get; set; }

    /// <summary>Server UTC time the check-in was accepted. Null = never checked in.</summary>
    public DateTime? CheckInTime { get; set; }

    /// <summary>Server UTC time of check-out (manual press receipt, or FirstOutsideAtUtc for auto).</summary>
    public DateTime? CheckOutTime { get; set; }

    public decimal? CheckInLatitude { get; set; }

    public decimal? CheckInLongitude { get; set; }

    /// <summary>Client-reported GPS accuracy (metres) at check-in, if supplied. Informational only.</summary>
    public double? CheckInAccuracyMeters { get; set; }

    public decimal? CheckOutLatitude { get; set; }

    public decimal? CheckOutLongitude { get; set; }

    public double? CheckOutAccuracyMeters { get; set; }

    /// <summary>(CheckOutTime - CheckInTime) in whole minutes, set at check-out. Null until then.</summary>
    public int? TotalDurationMinutes { get; set; }

    /// <summary>Derived primary status — see AttendanceService.DeriveStatus. Never computed on the client.</summary>
    public string AttendanceStatus { get; set; } = null!;

    /// <summary>Check-in was strictly after StartAtUtc + LateGraceMinutes.</summary>
    public bool IsLate { get; set; }

    /// <summary>Check-out was strictly before EndAtUtc - EarlyDepartureGraceMinutes.</summary>
    public bool LeftEarly { get; set; }

    /// <summary>True when the check-in fix arrived in Demo GPS mode.</summary>
    public bool IsDemoCheckIn { get; set; }

    /// <summary>True when the check-out fix arrived in Demo GPS mode.</summary>
    public bool IsDemoCheckOut { get; set; }

    /// <summary>IsDemoCheckIn || IsDemoCheckOut (denormalised for filtering).</summary>
    public bool IsDemoAttendance { get; set; }

    /// <summary>Manual | Auto | null (not checked out yet).</summary>
    public string? CheckOutSource { get; set; }

    // ---- live monitoring state (only meaningful while checked in) ----

    /// <summary>Distance (m) of the most recent accepted fix. Null until a fix is reported.</summary>
    public double? LastDistanceMeters { get; set; }

    public decimal? LastLatitude { get; set; }

    public decimal? LastLongitude { get; set; }

    public DateTime? LastLocationAt { get; set; }

    /// <summary>Consecutive outside-radius fixes since the last inside fix.</summary>
    public int ConsecutiveOutsideReadings { get; set; }

    /// <summary>Server UTC time of the first fix in the current outside run.</summary>
    public DateTime? FirstOutsideAtUtc { get; set; }

    public decimal? FirstOutsideLatitude { get; set; }

    public decimal? FirstOutsideLongitude { get; set; }

    /// <summary>Set when an administrator resolves an Incomplete record (audit trail).</summary>
    public DateTime? ResolvedAt { get; set; }

    public int? ResolvedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public virtual AttendanceSession Session { get; set; } = null!;

    public virtual User User { get; set; } = null!;

    public virtual User? ResolvedByNavigation { get; set; }
}

/// <summary>Primary attendance outcomes stored on AttendanceRecord.AttendanceStatus.</summary>
public static class AttendanceStatuses
{
    public const string Scheduled = "Scheduled";
    public const string Present = "Present";
    public const string Late = "Late";
    public const string LeftEarly = "Left Early";
    public const string Absent = "Absent";
    public const string Incomplete = "Incomplete";
}

/// <summary>How a check-out happened: member pressed the button, or the geofence monitor confirmed exit.</summary>
public static class AttendanceCheckOutSources
{
    public const string Manual = "Manual";
    public const string Auto = "Auto";
}
