using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Services;

// ============================================================
// GROUP ATTENDANCE — shared rules + finalisation
// ------------------------------------------------------------
// One place owns every attendance decision that the controller,
// the background finaliser and any future endpoint must agree on:
//   * which radii are legal, how many outside fixes confirm an
//     automatic check-out, when "starting soon" fires;
//   * the wall-clock -> UTC conversion for the session window;
//   * Late / LeftEarly flag maths and the primary-status rule;
//   * who counts as a group administrator (creator, or a live
//     member whose Role is "Admin" — the role CreateGroup already
//     stamps on the creator's member row);
//   * finalisation: turning a finished session's records into
//     Absent / Incomplete, exactly once (status transition under
//     a conditional update is the idempotency guard, the same
//     pattern GroupArrivalService uses for ArrivalNotified).
//
// Nothing here knows about HTTP. Distance maths is reused from
// GroupArrivalService.HaversineMeters so attendance and group
// arrival can never disagree about how far away a student is.
// ============================================================

/// <summary>Notification.Type values written for attendance events (all ≤ 30 chars, the column limit).</summary>
public static class AttendanceNotificationTypes
{
    public const string SessionCreated = "AttendanceCreated";
    public const string SessionCancelled = "AttendanceCancelled";
    public const string StartingSoon = "AttendanceStartingSoon";
    public const string CheckedIn = "AttendanceCheckedIn";
    public const string CheckedOut = "AttendanceCheckedOut";
    public const string MarkedLate = "AttendanceLate";
    public const string MarkedAbsent = "AttendanceAbsent";
    public const string Incomplete = "AttendanceIncomplete";
    public const string Resolved = "AttendanceResolved";
}

public static class AttendanceRules
{
    /// <summary>The only geofence radii an attendance session may use.</summary>
    public static readonly int[] AllowedRadiiMeters = { 100, 200, 300, 500 };

    /// <summary>Consecutive outside-radius fixes required before auto check-out confirms an exit.</summary>
    public const int AutoCheckOutOutsideReadings = 3;

    /// <summary>Send "starting soon" when the session starts within this window.</summary>
    public const int ApproachingWindowMinutes = 15;

    /// <summary>grace period bounds accepted by API validation.</summary>
    public const int MaxGraceMinutes = 480;

    public const int MaxTitleLength = 200;
    public const int MaxLocationNameLength = 200;

    /// <summary>
    /// Converts the session's wall-clock date/times into UTC instants.
    /// <paramref name="utcOffsetMinutes"/> is "local time is UTC + this
    /// many minutes" as reported by the creating device
    /// (-new Date().getTimezoneOffset() in JS; Pakistan = +300).
    /// When absent, the wall-clock values are interpreted in the
    /// server's local timezone — the same convention the rest of this
    /// API uses for DueDate/DueTime. Results are truncated to whole
    /// seconds (SQL datetime rounding) and Kind=Utc.
    /// </summary>
    public static (DateTime StartAtUtc, DateTime EndAtUtc) ToUtcWindow(
        DateOnly date, TimeOnly start, TimeOnly end, int? utcOffsetMinutes)
    {
        var startWall = DateTime.SpecifyKind(date.ToDateTime(start), DateTimeKind.Unspecified);
        var endWall = DateTime.SpecifyKind(date.ToDateTime(end), DateTimeKind.Unspecified);

        DateTime startUtc, endUtc;
        if (utcOffsetMinutes.HasValue)
        {
            var offset = TimeSpan.FromMinutes(utcOffsetMinutes.Value);
            startUtc = DateTime.SpecifyKind(startWall - offset, DateTimeKind.Utc);
            endUtc = DateTime.SpecifyKind(endWall - offset, DateTimeKind.Utc);
        }
        else
        {
            startUtc = TimeZoneInfo.ConvertTimeToUtc(startWall);
            endUtc = TimeZoneInfo.ConvertTimeToUtc(endWall);
        }

        return (TruncateToSeconds(startUtc), TruncateToSeconds(endUtc));
    }

    public static DateTime TruncateToSeconds(DateTime value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, DateTimeKind.Utc);

    /// <summary>
    /// Display status of a session right now. Stored Status only ever
    /// holds Scheduled / Completed / Cancelled; "Active" is derived so
    /// it can never go stale between sweeps.
    /// </summary>
    public static string EffectiveSessionStatus(AttendanceSession session, DateTime utcNow) =>
        session.Status switch
        {
            AttendanceSessionStatuses.Cancelled => AttendanceSessionStatuses.Cancelled,
            AttendanceSessionStatuses.Completed => AttendanceSessionStatuses.Completed,
            _ => utcNow >= session.EndAtUtc ? AttendanceSessionStatuses.Completed
                : utcNow >= session.StartAtUtc ? "Active"
                : AttendanceSessionStatuses.Scheduled,
        };

    /// <summary>
    /// Late / LeftEarly flags for a (would-be) check-in/check-out pair.
    /// Strictly-after / strictly-before: arriving exactly at
    /// start+grace is on time; leaving exactly at end-grace is not early.
    /// </summary>
    public static (bool IsLate, bool LeftEarly) ComputeFlags(
        AttendanceSession session, DateTime? checkInUtc, DateTime? checkOutUtc)
    {
        var isLate = checkInUtc.HasValue
            && checkInUtc.Value > session.StartAtUtc.AddMinutes(session.LateGraceMinutes);

        var leftEarly = checkOutUtc.HasValue
            && checkOutUtc.Value < session.EndAtUtc.AddMinutes(-session.EarlyDepartureGraceMinutes);

        return (isLate, leftEarly);
    }

    /// <summary>
    /// THE primary-status rule (spec §7). Priority order:
    ///   Absent (ended, never arrived) > Incomplete (arrived, never left,
    ///   session over) > Late (wins over Left Early as primary, but the
    ///   LeftEarly flag is preserved) > Left Early > Present.
    /// While the session is still running a checked-in member reads
    /// Present/Late — never Absent before the session ends.
    /// </summary>
    public static string DeriveStatus(
        DateTime? checkInUtc, DateTime? checkOutUtc,
        bool isLate, bool leftEarly, bool sessionEnded, bool sessionCancelled)
    {
        if (sessionCancelled)
        {
            // Records of a cancelled session are excluded from every
            // percentage/dashboard; their stored status is display-only.
            return checkInUtc == null ? AttendanceStatuses.Scheduled
                : CheckOutStatus(checkInUtc, checkOutUtc, isLate, leftEarly);
        }

        if (checkInUtc == null)
        {
            return sessionEnded ? AttendanceStatuses.Absent : AttendanceStatuses.Scheduled;
        }

        if (checkOutUtc == null)
        {
            return sessionEnded ? AttendanceStatuses.Incomplete
                : isLate ? AttendanceStatuses.Late : AttendanceStatuses.Present;
        }

        return CheckOutStatus(checkInUtc, checkOutUtc, isLate, leftEarly);
    }

    private static string CheckOutStatus(DateTime? checkInUtc, DateTime? checkOutUtc, bool isLate, bool leftEarly) =>
        isLate ? AttendanceStatuses.Late
        : leftEarly ? AttendanceStatuses.LeftEarly
        : AttendanceStatuses.Present;

    /// <summary>Whole minutes between two instants (rounded), never negative.</summary>
    public static int DurationMinutes(DateTime checkInUtc, DateTime checkOutUtc)
    {
        var minutes = (int)Math.Round((checkOutUtc - checkInUtc).TotalMinutes);
        return Math.Max(0, minutes);
    }

    /// <summary>Attended policy (spec §9): any accepted check-in counts — Present, Late, Left Early or Incomplete.</summary>
    public static bool IsAttended(AttendanceRecord record) => record.CheckInTime != null;

    /// <summary>Attendance percentage rounded to one decimal place; 0 when there are no eligible sessions.</summary>
    public static double Percentage(int attended, int eligible) =>
        eligible <= 0 ? 0d : Math.Round(attended * 100d / eligible, 1);
}

public sealed class AttendanceService(TodoSmartAlertsContext db, ILogger<AttendanceService> logger)
{
    // ------------------------------------------------------------
    // AUTHORISATION (mirrors ManagmentController's model)
    // ------------------------------------------------------------

    /// <summary>Creator OR live member — may see the group's attendance at all.</summary>
    public async Task<bool> IsLiveMemberAsync(int groupId, int userId, CancellationToken ct = default)
    {
        var utcNow = TemporaryMembers.NowUtc();
        return await db.GroupsUsers.AsNoTracking().AnyAsync(
            g => g.Id == groupId &&
                 (g.CreatedBy == userId ||
                  g.GroupMembers.Any(m => m.UserId == userId &&
                      (!m.IsTemporary || (m.ExpiresAtUtc != null && m.ExpiresAtUtc > utcNow)))),
            ct);
    }

    /// <summary>
    /// Who may create/manage sessions: the group creator, or a live
    /// member carrying the "Admin" role row (supervisors are Admins in
    /// this schema — there is no separate supervisor table to invent).
    /// </summary>
    public async Task<bool> IsGroupAdminAsync(int groupId, int userId, CancellationToken ct = default)
    {
        var utcNow = TemporaryMembers.NowUtc();
        var group = await db.GroupsUsers.AsNoTracking()
            .Where(g => g.Id == groupId)
            .Select(g => new { g.CreatedBy })
            .FirstOrDefaultAsync(ct);
        if (group == null) return false;
        if (group.CreatedBy == userId) return true;

        return await db.GroupMembers.AsNoTracking().WhereLive(utcNow).AnyAsync(
            m => m.GroupId == groupId && m.UserId == userId && m.Role == "Admin", ct);
    }

    /// <summary>
    /// Default eligibility snapshot: every live REGISTERED member,
    /// plus the creator (a creator without a member row is still a
    /// group member in every other endpoint of this API).
    /// External/temporary guests have no account to check in with,
    /// so they can never be attendance-eligible.
    /// </summary>
    public async Task<List<int>> EligibleMemberIdsAsync(int groupId, CancellationToken ct = default)
    {
        var utcNow = TemporaryMembers.NowUtc();
        var group = await db.GroupsUsers.AsNoTracking()
            .Where(g => g.Id == groupId)
            .Select(g => new { g.CreatedBy })
            .FirstOrDefaultAsync(ct);
        if (group == null) return new List<int>();

        var ids = await db.GroupMembers.AsNoTracking()
            .Where(m => m.GroupId == groupId && m.UserId != null)
            .WhereLive(utcNow)
            .Select(m => m.UserId!.Value)
            .Distinct()
            .ToListAsync(ct);

        if (!ids.Contains(group.CreatedBy)) ids.Add(group.CreatedBy);
        ids.Sort();
        return ids;
    }

    // ------------------------------------------------------------
    // NOTIFICATIONS (existing Notifications table — see model note
    // on AttendanceSessionId / nullable TaskId in the DbContext)
    // ------------------------------------------------------------

    public void QueueNotification(
        AttendanceSession session, int userId, int? senderId, string type, string message)
    {
        db.Notifications.Add(new Notification
        {
            TaskId = null,
            AttendanceSessionId = session.Id,
            UserId = userId,
            SenderId = senderId,
            Type = type,
            Message = message,
            IsRead = false,
            SentAt = DateTime.Now,
        });
    }

    // ------------------------------------------------------------
    // STATUS REFRESH + FINALISATION
    // ------------------------------------------------------------

    /// <summary>Recomputes a record's flags (if it has the relevant instants) and primary status.</summary>
    public void RefreshRecord(AttendanceSession session, AttendanceRecord record, DateTime utcNow)
    {
        if (record.CheckInTime != null)
        {
            record.IsLate = AttendanceRules.ComputeFlags(session, record.CheckInTime, record.CheckOutTime).IsLate;
        }
        if (record.CheckOutTime != null)
        {
            record.LeftEarly = AttendanceRules.ComputeFlags(session, record.CheckInTime, record.CheckOutTime).LeftEarly;
        }

        var ended = utcNow >= session.EndAtUtc || session.Status == AttendanceSessionStatuses.Completed;
        record.AttendanceStatus = AttendanceRules.DeriveStatus(
            record.CheckInTime, record.CheckOutTime, record.IsLate, record.LeftEarly,
            ended, session.Status == AttendanceSessionStatuses.Cancelled);
        record.UpdatedAt = utcNow;
    }

    /// <summary>
    /// Finalises one ended session: flips stored Status to Completed
    /// (claimed with a conditional update so two sweepers/workers can
    /// never both notify), then transitions records to Absent /
    /// Incomplete with their one-time notifications in the same save.
    /// Returns the number of records transitioned. Idempotent: a
    /// second call finds nothing to do.
    /// </summary>
    public async Task<int> FinalizeSessionAsync(int sessionId, CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;
        var session = await db.AttendanceSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session == null || session.Status == AttendanceSessionStatuses.Cancelled) return 0;
        if (utcNow < session.EndAtUtc) return 0;

        if (session.Status != AttendanceSessionStatuses.Completed)
        {
            var claimed = await db.AttendanceSessions
                .Where(s => s.Id == sessionId && s.Status == AttendanceSessionStatuses.Scheduled)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(s => s.Status, AttendanceSessionStatuses.Completed)
                    .SetProperty(s => s.UpdatedAt, utcNow), ct);
            if (claimed != 1) return 0; // another worker won the race
            session.Status = AttendanceSessionStatuses.Completed;
        }

        var records = await db.AttendanceRecords
            .Where(r => r.AttendanceSessionId == sessionId)
            .ToListAsync(ct);

        var transitioned = 0;
        foreach (var record in records)
        {
            var before = record.AttendanceStatus;
            RefreshRecord(session, record, utcNow);
            if (record.AttendanceStatus == before) continue;

            transitioned++;
            if (record.AttendanceStatus == AttendanceStatuses.Absent)
            {
                QueueNotification(session, record.UserId, session.CreatedBy,
                    AttendanceNotificationTypes.MarkedAbsent,
                    $"You were marked absent for \"{session.Title}\" ({session.LocationName}).");
            }
            else if (record.AttendanceStatus == AttendanceStatuses.Incomplete
                     && session.CreatedBy != record.UserId)
            {
                QueueNotification(session, session.CreatedBy, record.UserId,
                    AttendanceNotificationTypes.Incomplete,
                    $"\"{session.Title}\" has an incomplete attendance record that needs resolving.");
            }
        }

        if (transitioned > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "Attendance session {SessionId} finalised: {Count} record(s) transitioned.",
                sessionId, transitioned);
        }
        return transitioned;
    }

    /// <summary>
    /// Sends the one-time "starting soon" notification to every
    /// eligible member of sessions that start within the approaching
    /// window. Claim-first conditional update on StartNotifiedAt.
    /// Returns how many sessions were notified.
    /// </summary>
    public async Task<int> NotifyApproachingSessionsAsync(CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;
        var windowEnd = utcNow.AddMinutes(AttendanceRules.ApproachingWindowMinutes);

        var candidates = await db.AttendanceSessions.AsNoTracking()
            .Where(s => s.Status == AttendanceSessionStatuses.Scheduled
                        && s.StartNotifiedAt == null
                        && s.StartAtUtc > utcNow && s.StartAtUtc <= windowEnd)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var notified = 0;
        foreach (var sessionId in candidates)
        {
            var claimed = await db.AttendanceSessions
                .Where(s => s.Id == sessionId && s.StartNotifiedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.StartNotifiedAt, utcNow), ct);
            if (claimed != 1) continue;

            var session = await db.AttendanceSessions.FirstAsync(s => s.Id == sessionId, ct);
            var memberIds = await db.AttendanceRecords.AsNoTracking()
                .Where(r => r.AttendanceSessionId == sessionId)
                .Select(r => r.UserId)
                .ToListAsync(ct);

            foreach (var userId in memberIds)
            {
                if (userId == session.CreatedBy) continue;
                QueueNotification(session, userId, session.CreatedBy,
                    AttendanceNotificationTypes.StartingSoon,
                    $"Attendance \"{session.Title}\" at {session.LocationName} starts soon. Please reach the location to check in.");
            }
            await db.SaveChangesAsync(ct);
            notified++;
        }
        return notified;
    }
}
