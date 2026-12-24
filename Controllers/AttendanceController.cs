using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Controllers;

/// <summary>
/// ============================================================
/// GROUP LOCATION-BASED ATTENDANCE API
/// ------------------------------------------------------------
/// Routes (all under api/Attendance, JWT required):
///   POST   /sessions                                   create (group admin/creator)
///   PUT    /sessions/{id}                              update (admin; frozen after start except title/place name)
///   POST   /sessions/{id}/cancel                       cancel (admin, idempotent)
///   GET    /group/{groupId}/sessions                   list for a group (member)
///   GET    /sessions/{id}                              detail + my record + canManage + demoGpsAllowed
///   GET    /sessions/{id}/dashboard                    counts + member records (admin only)
///   GET    /sessions/{id}/members/{userId}             one member's record (admin only)
///   POST   /sessions/{id}/evaluate-location            distance preview, no writes (member)
///   POST   /sessions/{id}/check-in                     GPS check-in; SERVER recomputes distance
///   POST   /sessions/{id}/check-out                    manual check-out (position optional)
///   POST   /sessions/{id}/location-update              live fix while checked in; auto check-out after
///                                                      3 consecutive outside fixes
///   POST   /sessions/{id}/records/{userId}/resolve     admin resolves an Incomplete record
///   GET    /group/{groupId}/summary                    per-member percentages for the group
///   GET    /group/{groupId}/members/{userId}/summary   one member's percentage (self or admin)
///   GET    /history                                    filtered records (own, or group's if admin)
///   GET    /config                                     { demoGpsAllowed, approachingWindowMinutes }
///
/// GPS RULES (spec §4/§5): the client sends coordinates + mode only —
/// never a distance, never a status, never a time. The server
/// recomputes Haversine distance (GroupArrivalService), compares it
/// with the stored radius, and stamps its own UTC receive time.
/// "Demo" mode runs the IDENTICAL validation; the only differences
/// are (a) it is rejected unless Attendance:AllowDemoGps is enabled
/// in configuration (default false; true only in
/// appsettings.Development.json) and (b) the record is flagged
/// IsDemoAttendance so demo attendance can never masquerade as
/// physical attendance in a report.
/// ============================================================
[ApiController]
[Route("api/Attendance")]
[Authorize]
public class AttendanceController(
    TodoSmartAlertsContext db,
    AttendanceService attendance,
    IConfiguration configuration,
    ILogger<AttendanceController> logger) : ControllerBase
{
    // ------------------------------------------------------------
    // IDENTITY / CONFIG helpers
    // ------------------------------------------------------------

    private int? CurrentUserId => int.TryParse(
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("UserId"), out var id)
        ? id : null;

    private bool DemoGpsAllowed => configuration.GetValue<bool>("Attendance:AllowDemoGps");

    private static IActionResult Fail(int status, string message, string? code = null) =>
        new ObjectResult(new { success = false, message, code }) { StatusCode = status };

    private IActionResult NotAuthenticated() =>
        Fail(401, "Invalid or expired token.");

    // All attendance timestamps are UTC. SQL Server datetime2 does not
    // preserve DateTimeKind (values read back as Unspecified), so force
    // Utc kind before formatting — otherwise the ISO string has no
    // designator and clients parse UTC clock times as local time.
    private static string? Fmt(DateTime? value) =>
        value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc).ToString("o") : null;

    private static string MemberName(User user) =>
        string.IsNullOrWhiteSpace(((user.FirstName ?? "") + " " + (user.LastName ?? "")).Trim())
            ? "Group Member"
            : $"{user.FirstName} {user.LastName}".Trim();

    /// <summary>Lazily finalises a session whose window has ended (the background sweep does the same).</summary>
    private async Task LazyFinalizeAsync(int sessionId, CancellationToken ct)
    {
        var probe = await db.AttendanceSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Status, s.EndAtUtc })
            .FirstOrDefaultAsync(ct);
        if (probe != null && probe.Status == AttendanceSessionStatuses.Scheduled && DateTime.UtcNow >= probe.EndAtUtc)
        {
            await attendance.FinalizeSessionAsync(sessionId, ct);
        }
    }

    // ------------------------------------------------------------
    // PROJECTIONS
    // ------------------------------------------------------------

    private object SessionView(AttendanceSession s, string? groupName, bool canManage, DateTime utcNow) => new
    {
        id = s.Id,
        attendanceSessionId = s.Id,
        groupId = s.GroupId,
        groupName,
        createdBy = s.CreatedBy,
        title = s.Title,
        locationName = s.LocationName,
        latitude = (double)s.Latitude,
        longitude = (double)s.Longitude,
        radiusMeters = s.RadiusMeters,
        attendanceDate = s.AttendanceDate.ToString("yyyy-MM-dd"),
        startTime = s.StartTime.ToString("HH:mm:ss"),
        endTime = s.EndTime.ToString("HH:mm:ss"),
        startAtUtc = Fmt(s.StartAtUtc),
        endAtUtc = Fmt(s.EndAtUtc),
        lateGraceMinutes = s.LateGraceMinutes,
        earlyDepartureGraceMinutes = s.EarlyDepartureGraceMinutes,
        status = AttendanceRules.EffectiveSessionStatus(s, utcNow),
        storedStatus = s.Status,
        isCancelled = s.Status == AttendanceSessionStatuses.Cancelled,
        canManage,
        demoGpsAllowed = DemoGpsAllowed,
        serverNowUtc = Fmt(utcNow),
        createdAt = Fmt(s.CreatedAt),
    };

    private static object RecordView(AttendanceRecord r, string memberName) => new
    {
        id = r.Id,
        attendanceRecordId = r.Id,
        attendanceSessionId = r.AttendanceSessionId,
        userId = r.UserId,
        memberName,
        checkInTime = Fmt(r.CheckInTime),
        checkOutTime = Fmt(r.CheckOutTime),
        checkInLatitude = r.CheckInLatitude == null ? (double?)null : (double)r.CheckInLatitude.Value,
        checkInLongitude = r.CheckInLongitude == null ? (double?)null : (double)r.CheckInLongitude.Value,
        checkInAccuracyMeters = r.CheckInAccuracyMeters,
        checkOutLatitude = r.CheckOutLatitude == null ? (double?)null : (double)r.CheckOutLatitude.Value,
        checkOutLongitude = r.CheckOutLongitude == null ? (double?)null : (double)r.CheckOutLongitude.Value,
        checkOutAccuracyMeters = r.CheckOutAccuracyMeters,
        totalDurationMinutes = r.TotalDurationMinutes,
        attendanceStatus = r.AttendanceStatus,
        isLate = r.IsLate,
        leftEarly = r.LeftEarly,
        isDemoAttendance = r.IsDemoAttendance,
        isDemoCheckIn = r.IsDemoCheckIn,
        isDemoCheckOut = r.IsDemoCheckOut,
        checkOutSource = r.CheckOutSource,
        isCheckedIn = r.CheckInTime != null && r.CheckOutTime == null,
        lastDistanceMeters = r.LastDistanceMeters,
        lastLocationAt = Fmt(r.LastLocationAt),
        resolvedAt = Fmt(r.ResolvedAt),
        createdAt = Fmt(r.CreatedAt),
        updatedAt = Fmt(r.UpdatedAt),
    };

    private async Task<AttendanceRecord?> LoadRecordAsync(int sessionId, int userId, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.AttendanceRecords : db.AttendanceRecords.AsNoTracking();
        return await query
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.AttendanceSessionId == sessionId && r.UserId == userId, ct);
    }

    private async Task<AttendanceSession?> LoadSessionAsync(int sessionId, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.AttendanceSessions : db.AttendanceSessions.AsNoTracking();
        return await query.Include(s => s.Group)
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);
    }

    // ------------------------------------------------------------
    // VALIDATION
    // ------------------------------------------------------------

    private static string? ValidateSessionFields(SessionUpsertDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Title)) return "Attendance session title is required.";
        if (dto.Title.Trim().Length > AttendanceRules.MaxTitleLength)
            return $"Title must be {AttendanceRules.MaxTitleLength} characters or fewer.";
        if (string.IsNullOrWhiteSpace(dto.LocationName)) return "Location name is required.";
        if (dto.LocationName.Trim().Length > AttendanceRules.MaxLocationNameLength)
            return $"Location name must be {AttendanceRules.MaxLocationNameLength} characters or fewer.";
        if (!AttendanceRules.AllowedRadiiMeters.Contains(dto.RadiusMeters))
            return "Attendance radius must be one of 100, 200, 300 or 500 metres.";
        if (dto.Latitude is < -90 or > 90) return "Latitude must be between -90 and 90.";
        if (dto.Longitude is < -180 or > 180) return "Longitude must be between -180 and 180.";
        if (dto.EndTime <= dto.StartTime) return "End time must be later than start time.";
        if (dto.LateGraceMinutes is < 0 or > AttendanceRules.MaxGraceMinutes)
            return $"Late grace period must be between 0 and {AttendanceRules.MaxGraceMinutes} minutes.";
        if (dto.EarlyDepartureGraceMinutes is < 0 or > AttendanceRules.MaxGraceMinutes)
            return $"Early departure grace period must be between 0 and {AttendanceRules.MaxGraceMinutes} minutes.";
        if (dto.UtcOffsetMinutes.HasValue && dto.UtcOffsetMinutes is < -840 or > 840)
            return "UTC offset is out of range.";
        return null;
    }

    private static string? ValidateCoordinates(double? latitude, double? longitude, double? accuracy)
    {
        if (latitude.HasValue != longitude.HasValue)
            return "Latitude and Longitude must be supplied together.";
        if (latitude is < -90 or > 90) return "Latitude must be between -90 and 90.";
        if (longitude is < -180 or > 180) return "Longitude must be between -180 and 180.";
        if (accuracy is < 0 or > 100000) return "GPS accuracy is out of range.";
        return null;
    }

    private static bool TryParseMode(string? mode, out bool isDemo, out string? error)
    {
        isDemo = false;
        error = null;
        if (string.IsNullOrWhiteSpace(mode) || string.Equals(mode, "Real", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(mode, "Demo", StringComparison.OrdinalIgnoreCase))
        {
            isDemo = true;
            return true;
        }
        error = "Location mode must be \"Real\" or \"Demo\".";
        return false;
    }

    private IActionResult? RejectDemoIfNotAllowed(bool isDemo)
    {
        if (isDemo && !DemoGpsAllowed)
        {
            return Fail(403,
                "Demo GPS is disabled on this server. It can only be used in a development/demo environment (Attendance:AllowDemoGps).",
                "DEMO_NOT_ALLOWED");
        }
        return null;
    }

    private async Task<string?> OverlapErrorAsync(int groupId, DateTime startUtc, DateTime endUtc, int? excludeSessionId, CancellationToken ct)
    {
        var overlap = await db.AttendanceSessions.AsNoTracking().AnyAsync(s =>
            s.GroupId == groupId
            && s.Status != AttendanceSessionStatuses.Cancelled
            && (excludeSessionId == null || s.Id != excludeSessionId.Value)
            && s.StartAtUtc < endUtc && s.EndAtUtc > startUtc, ct);
        return overlap ? "This group already has an attendance session overlapping that time." : null;
    }

    // ------------------------------------------------------------
    // CONFIG
    // ------------------------------------------------------------

    [HttpGet("config")]
    public IActionResult GetConfig() => Ok(new
    {
        success = true,
        data = new
        {
            demoGpsAllowed = DemoGpsAllowed,
            approachingWindowMinutes = AttendanceRules.ApproachingWindowMinutes,
            allowedRadiiMeters = AttendanceRules.AllowedRadiiMeters,
            autoCheckOutOutsideReadings = AttendanceRules.AutoCheckOutOutsideReadings,
        },
    });

    // ------------------------------------------------------------
    // CREATE / UPDATE / CANCEL
    // ------------------------------------------------------------

    [HttpPost("sessions")]
    public async Task<IActionResult> CreateSession([FromBody] SessionUpsertDto dto, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        if (dto == null) return Fail(400, "Request body is required.");

        if (!await attendance.IsGroupAdminAsync(dto.GroupId, userId, ct))
        {
            return Fail(403, "Only the group creator or a group administrator can create an attendance session.");
        }

        if (ValidateSessionFields(dto) is string error) return Fail(400, error);

        var (startUtc, endUtc) = AttendanceRules.ToUtcWindow(
            dto.AttendanceDate, dto.StartTime, dto.EndTime, dto.UtcOffsetMinutes);
        var utcNow = DateTime.UtcNow;
        if (endUtc <= utcNow) return Fail(400, "Attendance session end time must be in the future.");

        if (await OverlapErrorAsync(dto.GroupId, startUtc, endUtc, null, ct) is string overlap)
            return Fail(409, overlap, "SESSION_OVERLAP");

        var eligible = await attendance.EligibleMemberIdsAsync(dto.GroupId, ct);
        var selected = ResolveSelectedMembers(dto.MemberUserIds, eligible);
        if (selected == null)
            return Fail(400, "One of the selected members is not a live registered member of this group.");

        var session = new AttendanceSession
        {
            GroupId = dto.GroupId,
            CreatedBy = userId,
            Title = dto.Title.Trim(),
            LocationName = dto.LocationName.Trim(),
            Latitude = (decimal)dto.Latitude,
            Longitude = (decimal)dto.Longitude,
            RadiusMeters = dto.RadiusMeters,
            AttendanceDate = dto.AttendanceDate,
            StartTime = dto.StartTime,
            EndTime = dto.EndTime,
            StartAtUtc = startUtc,
            EndAtUtc = endUtc,
            LateGraceMinutes = dto.LateGraceMinutes,
            EarlyDepartureGraceMinutes = dto.EarlyDepartureGraceMinutes,
            Status = AttendanceSessionStatuses.Scheduled,
            CreatedAt = utcNow,
            UpdatedAt = utcNow,
        };
        db.AttendanceSessions.Add(session);
        await db.SaveChangesAsync(ct); // assigns Id for the records + notifications below

        foreach (var memberId in selected)
        {
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                AttendanceSessionId = session.Id,
                UserId = memberId,
                AttendanceStatus = AttendanceStatuses.Scheduled,
                CreatedAt = utcNow,
                UpdatedAt = utcNow,
            });
            if (memberId != userId)
            {
                attendance.QueueNotification(session, memberId, userId,
                    AttendanceNotificationTypes.SessionCreated,
                    $"New attendance session \"{session.Title}\" at {session.LocationName} on {session.AttendanceDate:yyyy-MM-dd}.");
            }
        }
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Attendance session {SessionId} created for group {GroupId} by user {UserId}.",
            session.Id, dto.GroupId, userId);

        var groupName = await db.GroupsUsers.AsNoTracking()
            .Where(g => g.Id == dto.GroupId).Select(g => g.Name).FirstOrDefaultAsync(ct);
        return StatusCode(StatusCodes.Status201Created, new
        {
            success = true,
            message = "Attendance session created successfully.",
            data = SessionView(session, groupName, true, utcNow),
        });
    }

    [HttpPut("sessions/{sessionId:int}")]
    public async Task<IActionResult> UpdateSession(int sessionId, [FromBody] SessionUpsertDto dto, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        if (dto == null) return Fail(400, "Request body is required.");

        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (!await attendance.IsGroupAdminAsync(session.GroupId, userId, ct))
            return Fail(403, "Only the group creator or a group administrator can edit this session.");
        if (dto.GroupId != default && dto.GroupId != session.GroupId)
            return Fail(400, "An attendance session cannot be moved to another group.");
        if (session.Status == AttendanceSessionStatuses.Cancelled)
            return Fail(409, "A cancelled session cannot be edited.", "SESSION_CANCELLED");

        await LazyFinalizeAsync(sessionId, ct);
        session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session == null) return Fail(404, "Attendance session not found.");

        if (ValidateSessionFields(dto) is string error) return Fail(400, error);

        var utcNow = DateTime.UtcNow;
        var started = utcNow >= session.StartAtUtc || session.Status == AttendanceSessionStatuses.Completed;
        var scheduleChanged =
            dto.RadiusMeters != session.RadiusMeters ||
            dto.AttendanceDate != session.AttendanceDate ||
            dto.StartTime != session.StartTime ||
            dto.EndTime != session.EndTime ||
            Math.Abs(dto.Latitude - (double)session.Latitude) > 0.000001 ||
            Math.Abs(dto.Longitude - (double)session.Longitude) > 0.000001 ||
            dto.LateGraceMinutes != session.LateGraceMinutes ||
            dto.EarlyDepartureGraceMinutes != session.EarlyDepartureGraceMinutes;

        if (started && scheduleChanged)
        {
            return Fail(409,
                "Location, schedule, radius and grace periods are locked once a session has started. Only the title and location name can be changed now.",
                "SESSION_LOCKED");
        }
        if (session.Status == AttendanceSessionStatuses.Completed)
        {
            return Fail(409, "A completed session cannot be edited.", "SESSION_COMPLETED");
        }

        List<int>? selected = null;
        if (!started)
        {
            var (startUtc, endUtc) = AttendanceRules.ToUtcWindow(
                dto.AttendanceDate, dto.StartTime, dto.EndTime, dto.UtcOffsetMinutes);
            if (endUtc <= utcNow) return Fail(400, "Attendance session end time must be in the future.");
            if (await OverlapErrorAsync(session.GroupId, startUtc, endUtc, sessionId, ct) is string overlap)
                return Fail(409, overlap, "SESSION_OVERLAP");

            if (dto.MemberUserIds != null)
            {
                var eligible = await attendance.EligibleMemberIdsAsync(session.GroupId, ct);
                selected = ResolveSelectedMembers(dto.MemberUserIds, eligible);
                if (selected == null || selected.Count == 0)
                    return Fail(400, "Select at least one member, or leave member selection unchanged.");
            }

            session.Latitude = (decimal)dto.Latitude;
            session.Longitude = (decimal)dto.Longitude;
            session.RadiusMeters = dto.RadiusMeters;
            session.AttendanceDate = dto.AttendanceDate;
            session.StartTime = dto.StartTime;
            session.EndTime = dto.EndTime;
            session.StartAtUtc = startUtc;
            session.EndAtUtc = endUtc;
            session.LateGraceMinutes = dto.LateGraceMinutes;
            session.EarlyDepartureGraceMinutes = dto.EarlyDepartureGraceMinutes;
        }

        session.Title = dto.Title.Trim();
        session.LocationName = dto.LocationName.Trim();
        session.UpdatedAt = utcNow;

        if (selected != null)
        {
            var records = await db.AttendanceRecords
                .Where(r => r.AttendanceSessionId == sessionId)
                .ToListAsync(ct);
            foreach (var record in records)
            {
                if (!selected.Contains(record.UserId) && record.CheckInTime == null)
                {
                    db.AttendanceRecords.Remove(record);
                }
            }
            var kept = records.Where(r => selected.Contains(r.UserId)).Select(r => r.UserId).ToHashSet();
            foreach (var memberId in selected)
            {
                if (kept.Contains(memberId)) continue;
                db.AttendanceRecords.Add(new AttendanceRecord
                {
                    AttendanceSessionId = sessionId,
                    UserId = memberId,
                    AttendanceStatus = AttendanceStatuses.Scheduled,
                    CreatedAt = utcNow,
                    UpdatedAt = utcNow,
                });
                if (memberId != userId)
                {
                    attendance.QueueNotification(session, memberId, userId,
                        AttendanceNotificationTypes.SessionCreated,
                        $"You were added to attendance session \"{session.Title}\" at {session.LocationName}.");
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return Ok(new
        {
            success = true,
            message = "Attendance session updated successfully.",
            data = SessionView(session, session.Group?.Name, true, utcNow),
        });
    }

    [HttpPost("sessions/{sessionId:int}/cancel")]
    public async Task<IActionResult> CancelSession(int sessionId, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();

        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (!await attendance.IsGroupAdminAsync(session.GroupId, userId, ct))
            return Fail(403, "Only the group creator or a group administrator can cancel this session.");

        var utcNow = DateTime.UtcNow;
        if (session.Status == AttendanceSessionStatuses.Cancelled)
        {
            return Ok(new { success = true, message = "Attendance session is already cancelled.", data = SessionView(session, session.Group?.Name, true, utcNow) });
        }
        if (utcNow >= session.EndAtUtc || session.Status == AttendanceSessionStatuses.Completed)
        {
            await LazyFinalizeAsync(sessionId, ct);
            return Fail(409, "A session that has ended cannot be cancelled.", "SESSION_COMPLETED");
        }

        session.Status = AttendanceSessionStatuses.Cancelled;
        session.UpdatedAt = utcNow;

        var records = await db.AttendanceRecords
            .Where(r => r.AttendanceSessionId == sessionId)
            .ToListAsync(ct);
        foreach (var record in records)
        {
            attendance.RefreshRecord(session, record, utcNow);
            if (record.UserId != userId)
            {
                attendance.QueueNotification(session, record.UserId, userId,
                    AttendanceNotificationTypes.SessionCancelled,
                    $"Attendance session \"{session.Title}\" at {session.LocationName} has been cancelled.");
            }
        }
        await db.SaveChangesAsync(ct);

        return Ok(new
        {
            success = true,
            message = "Attendance session cancelled successfully.",
            data = SessionView(session, session.Group?.Name, true, utcNow),
        });
    }

    private static List<int>? ResolveSelectedMembers(List<int>? requested, List<int> eligible)
    {
        if (requested == null) return eligible;
        var clean = requested.Where(id => id > 0).Distinct().ToList();
        return clean.All(id => eligible.Contains(id)) ? clean : null;
    }

    // ------------------------------------------------------------
    // READS
    // ------------------------------------------------------------

    [HttpGet("group/{groupId:int}/sessions")]
    public async Task<IActionResult> GetGroupSessions(int groupId, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();

        var utcNow = DateTime.UtcNow;
        var group = await db.GroupsUsers.AsNoTracking()
            .Where(g => g.Id == groupId).Select(g => new { g.Name, g.CreatedBy })
            .FirstOrDefaultAsync(ct);
        if (group == null) return Fail(404, "Group not found.");
        if (!await attendance.IsLiveMemberAsync(groupId, userId, ct))
            return Fail(403, "You are not a member of this group.");

        var canManage = await attendance.IsGroupAdminAsync(groupId, userId, ct);

        var endedIds = await db.AttendanceSessions.AsNoTracking()
            .Where(s => s.GroupId == groupId && s.Status == AttendanceSessionStatuses.Scheduled && s.EndAtUtc <= utcNow)
            .Select(s => s.Id).ToListAsync(ct);
        foreach (var id in endedIds) await attendance.FinalizeSessionAsync(id, ct);

        var sessions = await db.AttendanceSessions.AsNoTracking()
            .Where(s => s.GroupId == groupId)
            .OrderByDescending(s => s.StartAtUtc)
            .ToListAsync(ct);

        var result = new List<object>();
        foreach (var s in sessions)
        {
            var records = await db.AttendanceRecords.AsNoTracking()
                .Where(r => r.AttendanceSessionId == s.Id)
                .ToListAsync(ct);
            var view = SessionView(s, group.Name, canManage, utcNow);
            // Counts ride alongside the session so the list screen needs no second call.
            result.Add(new
            {
                session = view,
                totalMembers = records.Count,
                presentCount = records.Count(r => r.AttendanceStatus == AttendanceStatuses.Present),
                lateCount = records.Count(r => r.CheckInTime != null && r.IsLate),
                leftEarlyCount = records.Count(r => r.LeftEarly),
                absentCount = records.Count(r => r.AttendanceStatus == AttendanceStatuses.Absent),
                myStatus = records.FirstOrDefault(r => r.UserId == userId)?.AttendanceStatus,
            });
        }

        return Ok(new
        {
            success = true,
            data = new
            {
                canManage,
                demoGpsAllowed = DemoGpsAllowed,
                sessions = result,
            },
        });
    }

    [HttpGet("sessions/{sessionId:int}")]
    public async Task<IActionResult> GetSession(int sessionId, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();

        await LazyFinalizeAsync(sessionId, ct);
        var session = await LoadSessionAsync(sessionId, tracking: false, ct);
        if (session == null) return Fail(404, "Attendance session not found.");

        var isMember = await attendance.IsLiveMemberAsync(session.GroupId, userId, ct);
        var canManage = await attendance.IsGroupAdminAsync(session.GroupId, userId, ct);
        var record = await LoadRecordAsync(sessionId, userId, tracking: false, ct);
        if (!isMember && record == null && !canManage)
            return Fail(403, "You are not a member of this group.");

        return Ok(new
        {
            success = true,
            data = new
            {
                session = SessionView(session, session.Group?.Name, canManage, DateTime.UtcNow),
                myRecord = record == null ? null : RecordView(record, MemberName(record.User)),
                canManage,
                isGroupMember = isMember,
                demoGpsAllowed = DemoGpsAllowed,
            },
        });
    }

    [HttpGet("sessions/{sessionId:int}/dashboard")]
    public async Task<IActionResult> GetDashboard(int sessionId, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();

        await LazyFinalizeAsync(sessionId, ct);
        var session = await LoadSessionAsync(sessionId, tracking: false, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (!await attendance.IsGroupAdminAsync(session.GroupId, userId, ct))
            return Fail(403, "Only the group creator or a group administrator can view the attendance dashboard.");

        var records = await db.AttendanceRecords.AsNoTracking()
            .Include(r => r.User)
            .Where(r => r.AttendanceSessionId == sessionId)
            .ToListAsync(ct);
        records = records.OrderBy(r => MemberName(r.User)).ToList();

        var attended = records.Count(AttendanceRules.IsAttended);
        return Ok(new
        {
            success = true,
            data = new
            {
                session = SessionView(session, session.Group?.Name, true, DateTime.UtcNow),
                totalMembers = records.Count,
                presentCount = records.Count(r => r.AttendanceStatus == AttendanceStatuses.Present),
                lateCount = records.Count(r => r.CheckInTime != null && r.IsLate),
                leftEarlyCount = records.Count(r => r.LeftEarly),
                absentCount = records.Count(r => r.AttendanceStatus == AttendanceStatuses.Absent),
                incompleteCount = records.Count(r => r.AttendanceStatus == AttendanceStatuses.Incomplete),
                attendancePercentage = AttendanceRules.Percentage(attended, records.Count),
                records = records.Select(r => (object)RecordView(r, MemberName(r.User))).ToList(),
            },
        });
    }

    [HttpGet("sessions/{sessionId:int}/members/{targetUserId:int}")]
    public async Task<IActionResult> GetMemberRecord(int sessionId, int targetUserId, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();

        await LazyFinalizeAsync(sessionId, ct);
        var session = await LoadSessionAsync(sessionId, tracking: false, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (!await attendance.IsGroupAdminAsync(session.GroupId, userId, ct))
            return Fail(403, "Only the group creator or a group administrator can view member attendance details.");

        var record = await LoadRecordAsync(sessionId, targetUserId, tracking: false, ct);
        if (record == null) return Fail(404, "No attendance record for this member in this session.");

        return Ok(new
        {
            success = true,
            data = new
            {
                session = SessionView(session, session.Group?.Name, true, DateTime.UtcNow),
                record = RecordView(record, MemberName(record.User)),
            },
        });
    }

    // ------------------------------------------------------------
    // GPS: EVALUATE / CHECK-IN / CHECK-OUT / LIVE UPDATE
    // ------------------------------------------------------------

    private static double DistanceTo(AttendanceSession session, double latitude, double longitude) =>
        GroupArrivalService.HaversineMeters(
            latitude, longitude, (double)session.Latitude, (double)session.Longitude);

    /// <summary>
    /// Shared gate for check-in style operations: live membership (or a
    /// snapshot record for read-only evaluation), session window, and
    /// the demo-mode authorisation switch. Returns an error result or null.
    /// </summary>
    private async Task<IActionResult?> GateSessionAsync(
        AttendanceSession session, int userId, bool allowAdminPreview, CancellationToken ct)
    {
        var isMember = await attendance.IsLiveMemberAsync(session.GroupId, userId, ct);
        var canManage = await attendance.IsGroupAdminAsync(session.GroupId, userId, ct);
        if (!isMember && !(allowAdminPreview && canManage))
            return Fail(403, "You are not a member of this group.");
        return null;
    }

    [HttpPost("sessions/{sessionId:int}/evaluate-location")]
    public async Task<IActionResult> EvaluateLocation(int sessionId, [FromBody] PositionDto dto, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        if (dto == null) return Fail(400, "Request body is required.");
        if (!TryParseMode(dto.Mode, out var isDemo, out var modeError)) return Fail(400, modeError!);
        if (RejectDemoIfNotAllowed(isDemo) is IActionResult demoError) return demoError;
        if (ValidateCoordinates(dto.Latitude, dto.Longitude, dto.AccuracyMeters) is string error) return Fail(400, error);
        if (dto.Latitude == null) return Fail(400, "Latitude and Longitude are required to check your location.");

        await LazyFinalizeAsync(sessionId, ct);
        var session = await LoadSessionAsync(sessionId, tracking: false, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (await GateSessionAsync(session, userId, allowAdminPreview: true, ct) is IActionResult gate) return gate;

        var record = await LoadRecordAsync(sessionId, userId, tracking: false, ct);
        var utcNow = DateTime.UtcNow;
        var distance = DistanceTo(session, dto.Latitude.Value, dto.Longitude.Value);
        var inside = distance <= session.RadiusMeters;

        string reasonCode;
        string message;
        if (session.Status == AttendanceSessionStatuses.Cancelled)
        {
            reasonCode = "cancelled";
            message = "This attendance session has been cancelled.";
        }
        else if (record == null)
        {
            reasonCode = "not-eligible";
            message = "You are not on the attendance list for this session.";
        }
        else if (record.CheckInTime != null)
        {
            reasonCode = "already-checked-in";
            message = "You have already checked in for this session.";
        }
        else if (utcNow < session.StartAtUtc)
        {
            reasonCode = "before-start";
            message = "The attendance session has not started yet. You can check in once it begins.";
        }
        else if (utcNow >= session.EndAtUtc)
        {
            reasonCode = "after-end";
            message = "This attendance session has ended. Check-in is closed.";
        }
        else if (!inside)
        {
            reasonCode = "outside";
            message = "You are outside the attendance area. Please reach the specified location to check in.";
        }
        else
        {
            reasonCode = "ok";
            message = "You are inside the attendance area. You can check in now.";
        }

        var canCheckIn = reasonCode == "ok";
        return Ok(new
        {
            success = true,
            data = new
            {
                distanceMeters = Math.Round(distance, 1),
                radiusMeters = session.RadiusMeters,
                isInside = inside,
                canCheckIn,
                reasonCode,
                message,
                isDemoPosition = isDemo,
                sessionActive = reasonCode is "ok" or "outside",
                serverNowUtc = Fmt(utcNow),
            },
        });
    }

    [HttpPost("sessions/{sessionId:int}/check-in")]
    public async Task<IActionResult> CheckIn(int sessionId, [FromBody] PositionDto dto, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        if (dto == null) return Fail(400, "Request body is required.");
        if (!TryParseMode(dto.Mode, out var isDemo, out var modeError)) return Fail(400, modeError!);
        if (RejectDemoIfNotAllowed(isDemo) is IActionResult demoError) return demoError;
        if (ValidateCoordinates(dto.Latitude, dto.Longitude, dto.AccuracyMeters) is string error) return Fail(400, error);
        if (dto.Latitude == null || dto.Longitude == null)
            return Fail(400, "Latitude and Longitude are required to check in.");

        await LazyFinalizeAsync(sessionId, ct);
        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (await GateSessionAsync(session, userId, allowAdminPreview: false, ct) is IActionResult gate) return gate;

        var record = await LoadRecordAsync(sessionId, userId, tracking: true, ct);
        if (record == null)
            return Fail(403, "You are not on the attendance list for this session.", "NOT_ELIGIBLE");

        var utcNow = DateTime.UtcNow;
        if (session.Status == AttendanceSessionStatuses.Cancelled)
            return Fail(409, "This attendance session has been cancelled.", "SESSION_CANCELLED");
        if (utcNow < session.StartAtUtc)
            return Fail(400, "The attendance session has not started yet. Check-in opens at the session start time.", "BEFORE_START");
        if (utcNow >= session.EndAtUtc)
            return Fail(400, "This attendance session has ended. Check-in is closed.", "AFTER_END");
        if (record.CheckInTime != null)
            return Fail(409, "You have already checked in for this session.", "ALREADY_CHECKED_IN");

        // SERVER-SIDE distance verdict — the client's own maths is never trusted.
        var distance = DistanceTo(session, dto.Latitude.Value, dto.Longitude.Value);
        if (distance > session.RadiusMeters)
        {
            return Fail(400,
                $"You are outside the attendance area. Please reach the specified location to check in. (Distance: {Math.Round(distance)} m, allowed radius: {session.RadiusMeters} m.)",
                "OUTSIDE_RADIUS");
        }

        var isLate = AttendanceRules.ComputeFlags(session, utcNow, null).IsLate;
        var status = AttendanceRules.DeriveStatus(utcNow, null, isLate, false, sessionEnded: false, sessionCancelled: false);

        // Conditional claim: exactly one concurrent check-in can win the row.
        var claimed = await db.AttendanceRecords
            .Where(r => r.Id == record.Id && r.CheckInTime == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.CheckInTime, utcNow)
                .SetProperty(r => r.CheckInLatitude, (decimal)dto.Latitude.Value)
                .SetProperty(r => r.CheckInLongitude, (decimal)dto.Longitude.Value)
                .SetProperty(r => r.CheckInAccuracyMeters, dto.AccuracyMeters)
                .SetProperty(r => r.IsLate, isLate)
                .SetProperty(r => r.IsDemoCheckIn, isDemo)
                .SetProperty(r => r.IsDemoAttendance, isDemo)
                .SetProperty(r => r.AttendanceStatus, status)
                .SetProperty(r => r.LastDistanceMeters, Math.Round(distance, 1))
                .SetProperty(r => r.LastLatitude, (decimal)dto.Latitude.Value)
                .SetProperty(r => r.LastLongitude, (decimal)dto.Longitude.Value)
                .SetProperty(r => r.LastLocationAt, utcNow)
                .SetProperty(r => r.ConsecutiveOutsideReadings, 0)
                .SetProperty(r => r.FirstOutsideAtUtc, (DateTime?)null)
                .SetProperty(r => r.UpdatedAt, utcNow), ct);
        if (claimed != 1)
            return Fail(409, "You have already checked in for this session.", "ALREADY_CHECKED_IN");

        db.ChangeTracker.Clear();
        var saved = await LoadRecordAsync(sessionId, userId, tracking: false, ct);
        var memberName = saved != null ? MemberName(saved.User) : "A member";

        if (session.CreatedBy != userId)
        {
            attendance.QueueNotification(session, session.CreatedBy, userId,
                AttendanceNotificationTypes.CheckedIn,
                $"{memberName} checked in to \"{session.Title}\"{(isDemo ? " (Demo GPS)" : "")}{(isLate ? " and is marked Late" : "")}.");
        }
        if (isLate)
        {
            attendance.QueueNotification(session, userId, session.CreatedBy,
                AttendanceNotificationTypes.MarkedLate,
                $"You checked in late to \"{session.Title}\"{(isDemo ? " (Demo GPS)" : "")}.");
        }
        await db.SaveChangesAsync(ct);

        return Ok(new
        {
            success = true,
            message = isLate ? "Checked in. You are marked as Late." : "Checked in successfully. You are inside the attendance area.",
            data = saved == null ? null : RecordView(saved, memberName),
        });
    }

    [HttpPost("sessions/{sessionId:int}/check-out")]
    public async Task<IActionResult> CheckOut(int sessionId, [FromBody] PositionDto? dto, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        dto ??= new PositionDto();
        if (!TryParseMode(dto.Mode, out var isDemo, out var modeError)) return Fail(400, modeError!);
        // A demo check-out is only meaningful when demo coordinates accompany it.
        var hasPosition = dto.Latitude != null || dto.Longitude != null;
        if (isDemo && !hasPosition)
            return Fail(400, "Demo check-out requires simulated coordinates. Send a position with Mode=Demo, or check out in Real mode.");
        if (RejectDemoIfNotAllowed(isDemo) is IActionResult demoError) return demoError;
        if (ValidateCoordinates(dto.Latitude, dto.Longitude, dto.AccuracyMeters) is string error) return Fail(400, error);

        await LazyFinalizeAsync(sessionId, ct);
        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session == null) return Fail(404, "Attendance session not found.");

        var record = await LoadRecordAsync(sessionId, userId, tracking: true, ct);
        if (record == null) return Fail(403, "You are not on the attendance list for this session.", "NOT_ELIGIBLE");
        if (record.CheckInTime == null)
            return Fail(400, "You have not checked in yet, so there is nothing to check out.", "NOT_CHECKED_IN");
        if (record.CheckOutTime != null)
            return Fail(409, "You have already checked out of this session.", "ALREADY_CHECKED_OUT");

        var utcNow = DateTime.UtcNow;
        var checkIn = record.CheckInTime.Value;
        var duration = AttendanceRules.DurationMinutes(checkIn, utcNow);
        var (isLate, leftEarly) = AttendanceRules.ComputeFlags(session, checkIn, utcNow);
        var status = AttendanceRules.DeriveStatus(checkIn, utcNow, isLate, leftEarly,
            sessionEnded: utcNow >= session.EndAtUtc,
            sessionCancelled: session.Status == AttendanceSessionStatuses.Cancelled);
        var demoOut = isDemo && hasPosition;

        var claimed = await db.AttendanceRecords
            .Where(r => r.Id == record.Id && r.CheckOutTime == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.CheckOutTime, utcNow)
                .SetProperty(r => r.CheckOutLatitude, dto.Latitude == null ? (decimal?)null : (decimal)dto.Latitude.Value)
                .SetProperty(r => r.CheckOutLongitude, dto.Longitude == null ? (decimal?)null : (decimal)dto.Longitude.Value)
                .SetProperty(r => r.CheckOutAccuracyMeters, dto.AccuracyMeters)
                .SetProperty(r => r.TotalDurationMinutes, duration)
                .SetProperty(r => r.IsLate, isLate)
                .SetProperty(r => r.LeftEarly, leftEarly)
                .SetProperty(r => r.IsDemoCheckOut, demoOut)
                .SetProperty(r => r.IsDemoAttendance, record.IsDemoCheckIn || demoOut)
                .SetProperty(r => r.CheckOutSource, AttendanceCheckOutSources.Manual)
                .SetProperty(r => r.AttendanceStatus, status)
                .SetProperty(r => r.UpdatedAt, utcNow), ct);
        if (claimed != 1)
            return Fail(409, "You have already checked out of this session.", "ALREADY_CHECKED_OUT");

        db.ChangeTracker.Clear();
        var saved = await LoadRecordAsync(sessionId, userId, tracking: false, ct);
        var memberName = saved != null ? MemberName(saved.User) : "A member";

        if (session.CreatedBy != userId)
        {
            attendance.QueueNotification(session, session.CreatedBy, userId,
                AttendanceNotificationTypes.CheckedOut,
                $"{memberName} checked out of \"{session.Title}\"{(demoOut ? " (Demo GPS)" : "")} after {duration} minutes{(leftEarly ? " (left early)" : "")}.");
        }
        await db.SaveChangesAsync(ct);

        return Ok(new
        {
            success = true,
            message = leftEarly ? "Checked out. You left early — this is noted on your record." : "Checked out successfully.",
            data = saved == null ? null : RecordView(saved, memberName),
        });
    }

    [HttpPost("sessions/{sessionId:int}/location-update")]
    public async Task<IActionResult> LocationUpdate(int sessionId, [FromBody] PositionDto dto, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        if (dto == null) return Fail(400, "Request body is required.");
        if (!TryParseMode(dto.Mode, out var isDemo, out var modeError)) return Fail(400, modeError!);
        if (RejectDemoIfNotAllowed(isDemo) is IActionResult demoError) return demoError;
        if (ValidateCoordinates(dto.Latitude, dto.Longitude, dto.AccuracyMeters) is string error) return Fail(400, error);
        if (dto.Latitude == null || dto.Longitude == null)
            return Fail(400, "Latitude and Longitude are required for a location update.");

        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (session.Status == AttendanceSessionStatuses.Cancelled)
            return Fail(409, "This attendance session has been cancelled.", "SESSION_CANCELLED");

        var record = await LoadRecordAsync(sessionId, userId, tracking: true, ct);
        if (record == null) return Fail(403, "You are not on the attendance list for this session.", "NOT_ELIGIBLE");
        if (record.CheckInTime == null)
            return Fail(400, "Check in before sending live location updates.", "NOT_CHECKED_IN");
        if (record.CheckOutTime != null)
            return Fail(409, "You have already checked out of this session.", "ALREADY_CHECKED_OUT");

        var utcNow = DateTime.UtcNow;
        var distance = DistanceTo(session, dto.Latitude.Value, dto.Longitude.Value);
        var inside = distance <= session.RadiusMeters;

        record.LastDistanceMeters = Math.Round(distance, 1);
        record.LastLatitude = (decimal)dto.Latitude.Value;
        record.LastLongitude = (decimal)dto.Longitude.Value;
        record.LastLocationAt = utcNow;
        record.UpdatedAt = utcNow;

        var autoCheckedOut = false;
        if (inside)
        {
            // One inside fix fully re-arms the monitor: no stale outside run survives.
            record.ConsecutiveOutsideReadings = 0;
            record.FirstOutsideAtUtc = null;
            record.FirstOutsideLatitude = null;
            record.FirstOutsideLongitude = null;
            await db.SaveChangesAsync(ct);
        }
        else
        {
            if (record.ConsecutiveOutsideReadings == 0)
            {
                record.FirstOutsideAtUtc = utcNow;
                record.FirstOutsideLatitude = (decimal)dto.Latitude.Value;
                record.FirstOutsideLongitude = (decimal)dto.Longitude.Value;
            }
            record.ConsecutiveOutsideReadings++;

            if (record.ConsecutiveOutsideReadings < AttendanceRules.AutoCheckOutOutsideReadings)
            {
                await db.SaveChangesAsync(ct);
            }
            else
            {
                // Confirmed exit: check out at the FIRST outside fix, not now.
                var exitAt = record.FirstOutsideAtUtc ?? utcNow;
                var exitLat = record.FirstOutsideLatitude;
                var exitLng = record.FirstOutsideLongitude;
                var checkIn = record.CheckInTime.Value;
                var duration = AttendanceRules.DurationMinutes(checkIn, exitAt);
                var (isLate, leftEarly) = AttendanceRules.ComputeFlags(session, checkIn, exitAt);
                var status = AttendanceRules.DeriveStatus(checkIn, exitAt, isLate, leftEarly,
                    sessionEnded: exitAt >= session.EndAtUtc, sessionCancelled: false);

                var claimed = await db.AttendanceRecords
                    .Where(r => r.Id == record.Id && r.CheckOutTime == null)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(r => r.CheckOutTime, exitAt)
                        .SetProperty(r => r.CheckOutLatitude, exitLat)
                        .SetProperty(r => r.CheckOutLongitude, exitLng)
                        .SetProperty(r => r.TotalDurationMinutes, duration)
                        .SetProperty(r => r.IsLate, isLate)
                        .SetProperty(r => r.LeftEarly, leftEarly)
                        .SetProperty(r => r.IsDemoCheckOut, isDemo)
                        .SetProperty(r => r.IsDemoAttendance, record.IsDemoCheckIn || isDemo)
                        .SetProperty(r => r.CheckOutSource, AttendanceCheckOutSources.Auto)
                        .SetProperty(r => r.AttendanceStatus, status)
                        .SetProperty(r => r.UpdatedAt, utcNow), ct);

                if (claimed == 1)
                {
                    autoCheckedOut = true;
                    db.ChangeTracker.Clear();
                    var freshSession = await LoadSessionAsync(sessionId, tracking: false, ct);
                    if (freshSession != null && freshSession.CreatedBy != userId)
                    {
                        var uname = await db.Users.AsNoTracking()
                            .Where(u => u.Id == userId)
                            .Select(u => new { u.FirstName, u.LastName })
                            .FirstOrDefaultAsync(ct);
                        var memberName = uname == null ? "A member" : $"{uname.FirstName} {uname.LastName}".Trim();
                        attendance.QueueNotification(freshSession, freshSession.CreatedBy, userId,
                            AttendanceNotificationTypes.CheckedOut,
                            $"{memberName} left \"{freshSession.Title}\" and was automatically checked out after {duration} minutes{(leftEarly ? " (left early)" : "")}.");
                        await db.SaveChangesAsync(ct);
                    }
                }
            }
        }

        var saved = await LoadRecordAsync(sessionId, userId, tracking: false, ct);
        return Ok(new
        {
            success = true,
            message = autoCheckedOut
                ? "You have left the attendance area. You were automatically checked out at the time you first left."
                : inside ? "Location updated. You are inside the attendance area."
                : "Location updated. You appear to be outside the attendance area.",
            data = new
            {
                autoCheckedOut,
                isInside = inside,
                distanceMeters = Math.Round(distance, 1),
                radiusMeters = session.RadiusMeters,
                outsideReadings = saved?.ConsecutiveOutsideReadings ?? record.ConsecutiveOutsideReadings,
                outsideReadingsNeeded = AttendanceRules.AutoCheckOutOutsideReadings,
                record = saved == null ? null : RecordView(saved, MemberName(saved.User)),
            },
        });
    }

    // ------------------------------------------------------------
    // RESOLVE INCOMPLETE
    // ------------------------------------------------------------

    [HttpPost("sessions/{sessionId:int}/records/{targetUserId:int}/resolve")]
    public async Task<IActionResult> ResolveRecord(int sessionId, int targetUserId, [FromBody] ResolveDto? dto, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        dto ??= new ResolveDto();

        await LazyFinalizeAsync(sessionId, ct);
        var session = await LoadSessionAsync(sessionId, tracking: true, ct);
        if (session == null) return Fail(404, "Attendance session not found.");
        if (!await attendance.IsGroupAdminAsync(session.GroupId, userId, ct))
            return Fail(403, "Only the group creator or a group administrator can resolve attendance records.");

        var record = await LoadRecordAsync(sessionId, targetUserId, tracking: true, ct);
        if (record == null) return Fail(404, "No attendance record for this member in this session.");
        if (record.AttendanceStatus != AttendanceStatuses.Incomplete || record.CheckInTime == null || record.CheckOutTime != null)
        {
            return Fail(409, "Only an Incomplete record (checked in, never checked out, session ended) can be resolved.", "NOT_INCOMPLETE");
        }

        var utcNow = DateTime.UtcNow;
        var checkOutAt = dto.CheckOutAtUtc.HasValue
            ? AttendanceRules.TruncateToSeconds(
                dto.CheckOutAtUtc.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dto.CheckOutAtUtc.Value, DateTimeKind.Utc)
                    : dto.CheckOutAtUtc.Value.ToUniversalTime())
            : session.EndAtUtc;

        if (checkOutAt < record.CheckInTime.Value || checkOutAt > session.EndAtUtc)
            return Fail(400, "Resolution check-out time must be between the member's check-in and the session end.");

        var checkIn = record.CheckInTime.Value;
        var duration = AttendanceRules.DurationMinutes(checkIn, checkOutAt);
        var (isLate, leftEarly) = AttendanceRules.ComputeFlags(session, checkIn, checkOutAt);
        var status = AttendanceRules.DeriveStatus(checkIn, checkOutAt, isLate, leftEarly, sessionEnded: true, sessionCancelled: false);

        var claimed = await db.AttendanceRecords
            .Where(r => r.Id == record.Id && r.CheckOutTime == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.CheckOutTime, checkOutAt)
                .SetProperty(r => r.TotalDurationMinutes, duration)
                .SetProperty(r => r.IsLate, isLate)
                .SetProperty(r => r.LeftEarly, leftEarly)
                .SetProperty(r => r.CheckOutSource, AttendanceCheckOutSources.Manual)
                .SetProperty(r => r.AttendanceStatus, status)
                .SetProperty(r => r.ResolvedAt, utcNow)
                .SetProperty(r => r.ResolvedBy, userId)
                .SetProperty(r => r.UpdatedAt, utcNow), ct);
        if (claimed != 1)
            return Fail(409, "This record has already been resolved or checked out.", "ALREADY_RESOLVED");

        db.ChangeTracker.Clear();
        var saved = await LoadRecordAsync(sessionId, targetUserId, tracking: false, ct);
        attendance.QueueNotification(session, targetUserId, userId,
            AttendanceNotificationTypes.Resolved,
            $"Your incomplete attendance for \"{session.Title}\" was resolved by a group administrator.");
        await db.SaveChangesAsync(ct);

        return Ok(new
        {
            success = true,
            message = "Incomplete attendance record resolved successfully.",
            data = saved == null ? null : RecordView(saved, MemberName(saved.User)),
        });
    }

    // ------------------------------------------------------------
    // SUMMARIES + HISTORY
    // ------------------------------------------------------------

    private sealed record MemberSummary(
        int UserId, string Name, int Eligible, int Attended,
        int Present, int Late, int LeftEarly, int Absent, int Incomplete, int Demo)
    {
        public double AttendancePercentage => AttendanceRules.Percentage(Attended, Eligible);
    }

    private static object MemberSummaryView(MemberSummary s) => new
    {
        userId = s.UserId,
        memberName = s.Name,
        totalSessions = s.Eligible,
        eligibleSessions = s.Eligible,
        attendedSessions = s.Attended,
        absentSessions = s.Absent,
        presentCount = s.Present,
        lateCount = s.Late,
        leftEarlyCount = s.LeftEarly,
        incompleteCount = s.Incomplete,
        demoSessions = s.Demo,
        attendancePercentage = s.AttendancePercentage,
    };

    /// <summary>
    /// Aggregates records of ENDED, non-cancelled sessions only — a
    /// session cannot make anyone Absent (or eligible) before it ends.
    /// </summary>
    private async Task<List<MemberSummary>> BuildMemberSummariesAsync(int groupId, int? onlyUserId, CancellationToken ct)
    {
        var utcNow = DateTime.UtcNow;
        var endedSessionIds = await db.AttendanceSessions.AsNoTracking()
            .Where(s => s.GroupId == groupId
                        && s.Status != AttendanceSessionStatuses.Cancelled
                        && s.EndAtUtc <= utcNow)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var query = db.AttendanceRecords.AsNoTracking()
            .Include(r => r.User)
            .Where(r => endedSessionIds.Contains(r.AttendanceSessionId));
        if (onlyUserId != null) query = query.Where(r => r.UserId == onlyUserId.Value);
        var records = await query.ToListAsync(ct);

        return records
            .GroupBy(r => r.UserId)
            .Select(g => new MemberSummary(
                g.Key,
                g.First().User == null ? "Group Member" : MemberName(g.First().User),
                g.Count(),
                g.Count(AttendanceRules.IsAttended),
                g.Count(r => r.AttendanceStatus == AttendanceStatuses.Present),
                g.Count(r => r.CheckInTime != null && r.IsLate),
                g.Count(r => r.LeftEarly),
                g.Count(r => r.AttendanceStatus == AttendanceStatuses.Absent),
                g.Count(r => r.AttendanceStatus == AttendanceStatuses.Incomplete),
                g.Count(r => r.IsDemoAttendance)))
            .OrderBy(s => s.Name)
            .ToList();
    }

    [HttpGet("group/{groupId:int}/summary")]
    public async Task<IActionResult> GetGroupSummary(int groupId, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        if (!await attendance.IsLiveMemberAsync(groupId, userId, ct))
            return Fail(403, "You are not a member of this group.");

        var utcNow = DateTime.UtcNow;
        var endedIds = await db.AttendanceSessions.AsNoTracking()
            .Where(s => s.GroupId == groupId && s.Status == AttendanceSessionStatuses.Scheduled && s.EndAtUtc <= utcNow)
            .Select(s => s.Id).ToListAsync(ct);
        foreach (var id in endedIds) await attendance.FinalizeSessionAsync(id, ct);

        var members = await BuildMemberSummariesAsync(groupId, null, ct);

        var endedSessions = await db.AttendanceSessions.AsNoTracking()
            .CountAsync(s => s.GroupId == groupId
                             && s.Status != AttendanceSessionStatuses.Cancelled
                             && s.EndAtUtc <= utcNow, ct);
        var upcomingSessions = await db.AttendanceSessions.AsNoTracking()
            .CountAsync(s => s.GroupId == groupId
                             && s.Status == AttendanceSessionStatuses.Scheduled
                             && s.EndAtUtc > utcNow, ct);

        // Overall percentage = mean of eligible members' percentages.
        var overall = members.Count == 0
            ? 0d
            : Math.Round(members.Average(m => m.AttendancePercentage), 1);

        return Ok(new
        {
            success = true,
            data = new
            {
                groupId,
                eligibleSessions = endedSessions,
                upcomingSessions,
                totalMembers = members.Count,
                overallAttendancePercentage = overall,
                members = members.Select(m => (object)MemberSummaryView(m)).ToList(),
            },
        });
    }

    [HttpGet("group/{groupId:int}/members/{targetUserId:int}/summary")]
    public async Task<IActionResult> GetMemberSummary(int groupId, int targetUserId, CancellationToken ct)
    {
        if (CurrentUserId is not int userId) return NotAuthenticated();
        if (targetUserId != userId && !await attendance.IsGroupAdminAsync(groupId, userId, ct))
            return Fail(403, "You can only view your own attendance percentage.");
        if (!await attendance.IsLiveMemberAsync(groupId, userId, ct)
            && targetUserId != userId)
        {
            return Fail(403, "You are not a member of this group.");
        }

        var utcNow = DateTime.UtcNow;
        var endedIds = await db.AttendanceSessions.AsNoTracking()
            .Where(s => s.GroupId == groupId && s.Status == AttendanceSessionStatuses.Scheduled && s.EndAtUtc <= utcNow)
            .Select(s => s.Id).ToListAsync(ct);
        foreach (var id in endedIds) await attendance.FinalizeSessionAsync(id, ct);

        var summaries = await BuildMemberSummariesAsync(groupId, targetUserId, ct);
        MemberSummary? mine = summaries.FirstOrDefault();
        if (mine == null)
        {
            var target = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == targetUserId, ct);
            mine = new MemberSummary(targetUserId,
                target == null ? "Group Member" : MemberName(target),
                0, 0, 0, 0, 0, 0, 0, 0);
        }

        return Ok(new { success = true, data = MemberSummaryView(mine) });
    }

    [HttpGet("history")]
    public async Task<IActionResult> GetHistory(
        [FromQuery] int? groupId,
        [FromQuery] int? userId,
        [FromQuery] string? status,
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        CancellationToken ct)
    {
        if (CurrentUserId is not int requesterId) return NotAuthenticated();

        // Scope rules: students only ever see their own records; group
        // admins may scope to their group (and optionally one member).
        int? effectiveUserId = userId;
        if (groupId != null)
        {
            var canManage = await attendance.IsGroupAdminAsync(groupId.Value, requesterId, ct);
            if (!canManage)
            {
                if (effectiveUserId != null && effectiveUserId.Value != requesterId)
                    return Fail(403, "You can only view your own attendance history.");
                effectiveUserId = requesterId;
            }
            if (!await attendance.IsLiveMemberAsync(groupId.Value, requesterId, ct) && !canManage)
                return Fail(403, "You are not a member of this group.");

            var utcNow = DateTime.UtcNow;
            var endedIds = await db.AttendanceSessions.AsNoTracking()
                .Where(s => s.GroupId == groupId.Value && s.Status == AttendanceSessionStatuses.Scheduled && s.EndAtUtc <= utcNow)
                .Select(s => s.Id).ToListAsync(ct);
            foreach (var id in endedIds) await attendance.FinalizeSessionAsync(id, ct);
        }
        else
        {
            if (effectiveUserId != null && effectiveUserId.Value != requesterId)
                return Fail(403, "You can only view your own attendance history. Specify a group to view group attendance as an administrator.");
            effectiveUserId = requesterId;
        }

        var query = db.AttendanceRecords.AsNoTracking()
            .Include(r => r.User)
            .Include(r => r.Session)
            .ThenInclude(s => s.Group)
            .Where(r => r.Session.Status != AttendanceSessionStatuses.Cancelled);
        if (effectiveUserId != null) query = query.Where(r => r.UserId == effectiveUserId.Value);
        if (groupId != null) query = query.Where(r => r.Session.GroupId == groupId.Value);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(r => r.AttendanceStatus == status);
        if (dateFrom != null) query = query.Where(r => r.Session.AttendanceDate >= dateFrom.Value);
        if (dateTo != null) query = query.Where(r => r.Session.AttendanceDate <= dateTo.Value);

        var records = await query
            .OrderByDescending(r => r.Session.AttendanceDate)
            .ThenBy(r => r.Session.StartTime)
            .ThenBy(r => r.User.FirstName)
            .ToListAsync(ct);

        var data = records.Select(r => (object)new
        {
            record = RecordView(r, MemberName(r.User)),
            session = SessionView(r.Session, r.Session.Group?.Name, false, DateTime.UtcNow),
            groupId = r.Session.GroupId,
        }).ToList();

        return Ok(new { success = true, data });
    }
}

// ------------------------------------------------------------
// DTOs (client sends facts only — never distance/status/time)
// ------------------------------------------------------------

public class SessionUpsertDto
{
    public int GroupId { get; set; }

    [Required, StringLength(AttendanceRules.MaxTitleLength)]
    public string Title { get; set; } = "";

    [Required, StringLength(AttendanceRules.MaxLocationNameLength)]
    public string LocationName { get; set; } = "";

    public double Latitude { get; set; }
    public double Longitude { get; set; }

    public int RadiusMeters { get; set; }

    public DateOnly AttendanceDate { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }

    public int LateGraceMinutes { get; set; }
    public int EarlyDepartureGraceMinutes { get; set; }

    /// <summary>Local = UTC + this many minutes, from the creating device. Null = server timezone.</summary>
    public int? UtcOffsetMinutes { get; set; }

    /// <summary>
    /// Optional explicit eligibility list. Null = all live registered
    /// members (+ creator). Every id must be a live registered member
    /// of the group — validated server-side.
    /// </summary>
    public List<int>? MemberUserIds { get; set; }
}

public class PositionDto
{
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? AccuracyMeters { get; set; }

    /// <summary>"Real" (default) or "Demo". Demo requires Attendance:AllowDemoGps.</summary>
    public string? Mode { get; set; }
}

public class ResolveDto
{
    /// <summary>Check-out instant to record. Null = session EndAtUtc. Unspecified kind is treated as UTC.</summary>
    public DateTime? CheckOutAtUtc { get; set; }
}
