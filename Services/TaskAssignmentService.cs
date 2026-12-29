using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;
using TodoTask = TODOLISTAPI.Models.Task;

namespace TODOLISTAPI.Services;

// ============================================================
// NEAREST-MEMBER TASK ASSIGNMENT SERVICE (Feature 8)
// ------------------------------------------------------------
// The single place that decides who gets offered a group task,
// in which order, and what happens on Accept / Decline / Timeout.
//
// THE ONE RULE (spec §16):
//   ONE TASK + ONE ACTIVE REQUEST + ONE RECIPIENT AT A TIME +
//   ONE FINAL ASSIGNEE. The task is never broadcast to the group.
//
// WHY THE GUARDS ARE CONDITIONAL UPDATES
//   Two members can respond (or the timeout sweep can fire) within
//   the same instant. Every state transition below is therefore a
//   conditional ExecuteUpdateAsync ("only if still Pending") whose
//   affected-row count decides the winner, wrapped in a transaction
//   so partial transitions roll back. SQL Server serialises the
//   row updates, so exactly one writer can move a request from
//   Pending -> Accepted/Declined/TimedOut, and exactly one writer
//   can claim the process's CurrentRequestId when advancing.
//   A modified client cannot win a race by being fast.
//
// ELIGIBILITY (spec §2)
//   Active registered group members only (TemporaryMembers.WhereLive),
//   excluding the task creator (spec §2.6 — the creator already knows
//   the task) and anyone already offered in this process (or in prior
//   processes, unless the admin explicitly retries them on restart).
//   Every candidate needs a sufficiently fresh location: the latest
//   Users.LastLatitude/LastLongitude/LastLocationUpdatedAt written by
//   UserController.UpdateLocation (and GroupArrival location updates),
//   newer than TaskAssignment:LocationMaxAgeMinutes. Locations that
//   are missing, invalid or stale EXCLUDE the member — they are never
//   assumed to still be standing somewhere old.
//
// DISTANCE
//   Haversine on the task's stored destination vs. the member's
//   coordinates — the same formula the frontend uses
//   (src/services/location.js haversineMeters, R = 6371000 m), so the
//   number shown to the user matches the number that ordered the queue.
//
// DEVELOPMENT GPS SIMULATION
//   While GpsSimulation:Enabled is true (appsettings.Development.json),
//   a member's DevLocationOverrides row — if present — is used instead
//   of real GPS and every result is flagged IsSimulatedLocation = true.
//   Real coordinates are never overwritten; with simulation disabled
//   (production) the overrides table is ignored entirely.
// ============================================================
public sealed class TaskAssignmentService
{
    // ---- canonical status vocabulary -------------------------
    public const string ProcessPending = "Pending";
    public const string ProcessAssigned = "Assigned";
    public const string ProcessExhausted = "Exhausted";
    public const string ProcessCancelled = "Cancelled";

    public const string RequestPending = "Pending";
    public const string RequestAccepted = "Accepted";
    public const string RequestDeclined = "Declined";
    public const string RequestTimedOut = "TimedOut";
    public const string RequestCancelled = "Cancelled";

    public const string NotificationOfferType = "TaskAssignmentOffer";
    public const string NotificationExhaustedType = "TaskAssignmentExhausted";

    public const int DefaultResponseTimeoutMinutes = 2;
    public const int MinResponseTimeoutMinutes = 1;
    public const int MaxResponseTimeoutMinutes = 60;

    // Task statuses that make an in-flight process pointless.
    private static readonly string[] TerminalTaskStatuses =
        ["Done", "Completed", "Cancelled", "Ignored", "Expired"];

    private readonly IConfiguration _configuration;
    private readonly ILogger<TaskAssignmentService> _logger;
    private readonly IServiceScopeFactory _scopeFactory;

    public TaskAssignmentService(
        IConfiguration configuration,
        ILogger<TaskAssignmentService> logger,
        IServiceScopeFactory scopeFactory)
    {
        _configuration = configuration;
        _logger = logger;
        _scopeFactory = scopeFactory;
    }

    // ============================================================
    // CONFIGURATION (spec §2 / §3 — nothing hardcoded per call)
    // ============================================================
    public int DefaultTimeoutMinutes =>
        _configuration.GetValue<int?>("TaskAssignment:ResponseTimeoutMinutes") ?? DefaultResponseTimeoutMinutes;

    public double LocationMaxAgeMinutes =>
        _configuration.GetValue<double?>("TaskAssignment:LocationMaxAgeMinutes") ?? 5d;

    public bool SimulationEnabled =>
        _configuration.GetValue<bool>("GpsSimulation:Enabled");

    public int ResolveTimeoutMinutes(int? requested)
    {
        var value = requested ?? DefaultTimeoutMinutes;
        return Math.Clamp(value, MinResponseTimeoutMinutes, MaxResponseTimeoutMinutes);
    }

    // ============================================================
    // RESULT TYPES
    // ============================================================
    public sealed record AssignmentStartResult(
        bool Started,
        string Message,
        TaskAssignmentProcess? Process,
        TaskAssignmentRequest? CurrentRequest,
        AssignmentCandidate? CurrentRecipient);

    public sealed record AssignmentActionResult(
        bool Success,
        string Message,
        TaskAssignmentRequest? Request,
        TaskAssignmentProcess? Process);

    public sealed record AssignmentCandidate(
        int UserId,
        string Name,
        double DistanceInMeters,
        bool IsSimulated);

    public sealed record MemberLocation(
        int UserId,
        double Latitude,
        double Longitude,
        DateTime UpdatedAt,
        bool IsSimulated);

    // ============================================================
    // DISTANCE — Haversine, matching the frontend's haversineMeters
    // ============================================================
    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadiusMeters = 6371000d;
        var toRadians = Math.PI / 180d;
        var dLat = (lat2 - lat1) * toRadians;
        var dLon = (lon2 - lon1) * toRadians;
        var a = Math.Sin(dLat / 2d) * Math.Sin(dLat / 2d) +
                Math.Cos(lat1 * toRadians) * Math.Cos(lat2 * toRadians) *
                Math.Sin(dLon / 2d) * Math.Sin(dLon / 2d);
        return earthRadiusMeters * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
    }

    public static string FormatDistance(double meters) =>
        meters >= 1000d ? $"{meters / 1000d:0.##} km" : $"{meters:0} m";

    // ============================================================
    // LOCATION RESOLUTION (spec §2 — freshness + simulation)
    // ============================================================
    /// <summary>
    /// Latest usable location for a member, or null when the member has
    /// no location, an invalid one, or a stale one. A null result never
    /// falls back to an old cached fix (spec §2: "Never assume an
    /// unavailable location is the member's actual location").
    /// Dev-only simulated overrides bypass the freshness window on
    /// purpose: the developer pinned those coordinates for a test.
    /// </summary>
    public async Task<MemberLocation?> ResolveMemberLocationAsync(
        TodoSmartAlertsContext db, int userId, DateTime now)
    {
        if (SimulationEnabled)
        {
            var overrideRow = await db.DevLocationOverrides.AsNoTracking()
                .FirstOrDefaultAsync(o => o.UserId == userId);

            if (overrideRow != null)
            {
                return new MemberLocation(
                    userId,
                    (double)overrideRow.Latitude,
                    (double)overrideRow.Longitude,
                    overrideRow.UpdatedAt,
                    IsSimulated: true);
            }
        }

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.LastLatitude, u.LastLongitude, u.LastLocationUpdatedAt })
            .FirstOrDefaultAsync();

        if (user == null ||
            user.LastLatitude == null || user.LastLongitude == null ||
            user.LastLocationUpdatedAt == null)
        {
            return null;
        }

        var lat = (double)user.LastLatitude.Value;
        var lng = (double)user.LastLongitude.Value;

        // Reject invalid coordinates outright (defensive: the update
        // endpoints already validate, but old rows may predate that).
        if (!double.IsFinite(lat) || lat < -90d || lat > 90d ||
            !double.IsFinite(lng) || lng < -180d || lng > 180d)
        {
            return null;
        }

        var ageMinutes = (now - user.LastLocationUpdatedAt.Value).TotalMinutes;
        if (ageMinutes > LocationMaxAgeMinutes)
        {
            return null; // stale fix — the member may be anywhere else by now
        }

        return new MemberLocation(userId, lat, lng, user.LastLocationUpdatedAt.Value, IsSimulated: false);
    }

    // ============================================================
    // CANDIDATES (spec §2 — sort nearest to farthest)
    // ============================================================
    /// <summary>
    /// Eligible members for this task, sorted nearest first. Excludes the
    /// creator, excluded user ids (already offered / declined / timed out),
    /// and members whose location is missing, invalid or stale.
    /// </summary>
    public async Task<List<AssignmentCandidate>> ComputeCandidatesAsync(
        TodoSmartAlertsContext db,
        TodoTask task,
        HashSet<int> excludeUserIds,
        DateTime now)
    {
        var nowPkt = AppClock.Now;

        var members = await db.GroupMembers.AsNoTracking()
            .Where(m => m.GroupId == task.GroupId!.Value &&
                        m.UserId != null &&
                        m.User != null &&
                        m.User.IsActive == true)
            .WhereLive(nowPkt)
            .Select(m => new { UserId = m.UserId!.Value, m.User!.FirstName, m.User!.LastName })
            .Distinct()
            .ToListAsync();

        var candidates = new List<AssignmentCandidate>();

        foreach (var member in members)
        {
            if (member.UserId == task.CreatedBy) continue;
            if (excludeUserIds.Contains(member.UserId)) continue;

            var location = await ResolveMemberLocationAsync(db, member.UserId, now);
            if (location == null) continue; // unavailable/stale/invalid location => ineligible

            var distance = HaversineMeters(
                (double)(task.Latitude ?? 0m),
                (double)(task.Longitude ?? 0m),
                location.Latitude,
                location.Longitude);

            candidates.Add(new AssignmentCandidate(
                member.UserId,
                $"{member.FirstName} {member.LastName}".Trim(),
                distance,
                location.IsSimulated));
        }

        return candidates
            .OrderBy(c => c.DistanceInMeters)
            .ThenBy(c => c.UserId)
            .ToList();
    }

    // ============================================================
    // START — for a task that was just created (spec §11.A)
    // Called from ManagmentController.CreateTask INSIDE its
    // transaction; the task row already carries its Id.
    // ============================================================
    public async Task<AssignmentStartResult> StartForNewTaskAsync(
        TodoSmartAlertsContext db, TodoTask task, int creatorId, int? timeoutMinutes)
    {
        var now = AppClock.Now;
        var candidates = await ComputeCandidatesAsync(db, task, new HashSet<int>(), now);

        if (candidates.Count == 0)
        {
            return new AssignmentStartResult(
                false,
                $"No eligible group member has a GPS location from the last {LocationMaxAgeMinutes:0} minutes, " +
                "so the task was created unassigned instead of being offered to an inaccurate location. " +
                "You can start nearest-member assignment from the task later.",
                null, null, null);
        }

        return await CreateProcessAsync(db, task, creatorId, ResolveTimeoutMinutes(timeoutMinutes), candidates, now);
    }

    // ============================================================
    // START — for an existing task (spec §10 assign-nearest) and
    // RESTART (spec §8/§10 restart-assignment).
    // ============================================================
    public async Task<AssignmentStartResult> StartForExistingTaskAsync(
        TodoSmartAlertsContext db, int taskId, int requesterId, int? timeoutMinutes,
        bool retryDeclined, bool isRestart)
    {
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId);
        if (task == null)
        {
            return new AssignmentStartResult(false, "Task not found.", null, null, null);
        }

        if (!task.GroupId.HasValue)
        {
            return new AssignmentStartResult(false, "Nearest-member assignment is only available for group tasks.", null, null, null);
        }

        if (!task.Latitude.HasValue || !task.Longitude.HasValue)
        {
            return new AssignmentStartResult(false, "This task has no destination location, so distances cannot be calculated.", null, null, null);
        }

        if (task.IsGroupArrival)
        {
            return new AssignmentStartResult(false, "Group-arrival tasks already have their own arrival system.", null, null, null);
        }

        if (TerminalTaskStatuses.Contains(task.Status ?? "", StringComparer.OrdinalIgnoreCase))
        {
            return new AssignmentStartResult(false, "This task is no longer active.", null, null, null);
        }

        // A task that already has an assignee is finished for the assignment
        // engine. Starting or restarting an offer here would send the task out
        // again while the accepted member still holds it (the "assigned, then
        // exhausted / assigned to another" bug). Reassignment is a manual edit.
        if (task.AssignedTo.HasValue)
        {
            var assignee = await db.Users.AsNoTracking()
                .Where(u => u.Id == task.AssignedTo.Value)
                .Select(u => new { u.FirstName, u.LastName })
                .FirstOrDefaultAsync();
            var assigneeName = assignee == null
                ? "a group member"
                : $"{assignee.FirstName} {assignee.LastName}".Trim();

            return new AssignmentStartResult(
                false,
                $"This task is already assigned to {assigneeName}. Nearest-member assignment cannot be restarted for an assigned task. " +
                "To change the assignee, edit the task manually.",
                null, null, null);
        }

        var (allowed, denialReason) = await CanManageAsync(db, task, requesterId);
        if (!allowed)
        {
            return new AssignmentStartResult(false, denialReason ?? "Only the task creator or a group admin can manage assignment.", null, null, null);
        }

        var now = AppClock.Now;

        // One active process per task (also enforced by a filtered unique
        // index): a plain start refuses; a restart cancels the old process.
        // AsNoTracking + ExecuteUpdate keeps this correct even when the
        // caller reuses a context that already tracks the process row.
        var active = await db.TaskAssignmentProcesses.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TaskId == taskId && p.ProcessStatus == ProcessPending);

        if (active != null)
        {
            if (!isRestart)
            {
                return new AssignmentStartResult(false, "A nearest-member assignment is already in progress for this task.", active, null, null);
            }

            await db.TaskAssignmentProcesses
                .Where(p => p.Id == active.Id && p.ProcessStatus == ProcessPending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.ProcessStatus, ProcessCancelled)
                    .SetProperty(p => p.CompletedAt, now)
                    .SetProperty(p => p.CancelReason, "Restarted by an administrator")
                    .SetProperty(p => p.CurrentMemberUserId, (int?)null)
                    .SetProperty(p => p.CurrentRequestId, (int?)null));

            // Cancel any offer left pending on the old process.
            var restartedOverOffers = await db.TaskAssignmentRequests
                .Where(r => r.ProcessId == active.Id && r.RequestStatus == RequestPending)
                .Select(r => new { r.TaskId, r.OfferedToUserId })
                .ToListAsync();

            await db.TaskAssignmentRequests
                .Where(r => r.ProcessId == active.Id && r.RequestStatus == RequestPending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.RequestStatus, RequestCancelled)
                    .SetProperty(r => r.RespondedAt, now));

            foreach (var offer in restartedOverOffers)
            {
                await RetractOfferNotificationsAsync(db, offer.TaskId, offer.OfferedToUserId);
            }
        }

        // Who must not be contacted again? Without an explicit retry,
        // everyone who already declined/timed out for THIS task stays out
        // (spec §8: "prevent previously declined or timed-out members from
        // being contacted again unless the administrator explicitly
        // chooses to retry them").
        var excludeUserIds = new HashSet<int>();
        var hasPriorOffers = false;
        if (!retryDeclined)
        {
            var processIds = await db.TaskAssignmentProcesses
                .Where(p => p.TaskId == taskId)
                .Select(p => p.Id)
                .ToListAsync();

            if (processIds.Count > 0)
            {
                hasPriorOffers = true;
                var excluded = await db.TaskAssignmentRequests
                    .Where(r => processIds.Contains(r.ProcessId) &&
                                (r.RequestStatus == RequestDeclined || r.RequestStatus == RequestTimedOut))
                    .Select(r => r.OfferedToUserId)
                    .Distinct()
                    .ToListAsync();
                excludeUserIds.UnionWith(excluded);
            }
        }

        var candidates = await ComputeCandidatesAsync(db, task, excludeUserIds, now);

        if (candidates.Count == 0)
        {
            // Two different "nobody available" situations with different
            // guidance (spec §2 vs §8).
            return new AssignmentStartResult(
                false,
                hasPriorOffers
                    ? "No new eligible members remain — everyone else declined, timed out, or has no fresh GPS location. " +
                      "Restart with \"retry declined members\" to contact them again, or assign the task manually."
                    : $"No eligible group member has a GPS location from the last {LocationMaxAgeMinutes:0} minutes. " +
                      "Ask members to open the app (so their location updates) and try again.",
                null, null, null);
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        var result = await CreateProcessAsync(db, task, requesterId, ResolveTimeoutMinutes(timeoutMinutes), candidates, now);
        await transaction.CommitAsync();
        return result;
    }

    /// <summary>Shared tail of both start paths: process + first offer + ONE private notification.</summary>
    private async Task<AssignmentStartResult> CreateProcessAsync(
        TodoSmartAlertsContext db, TodoTask task, int creatorId,
        int timeoutMinutes, List<AssignmentCandidate> candidates, DateTime now)
    {
        var recipient = candidates[0];

        var process = new TaskAssignmentProcess
        {
            TaskId = task.Id,
            GroupId = task.GroupId!.Value,
            CreatedBy = creatorId,
            ProcessStatus = ProcessPending,
            ResponseTimeoutMinutes = timeoutMinutes,
            OffersSent = 0,
            StartedAt = now
        };
        db.TaskAssignmentProcesses.Add(process);
        await db.SaveChangesAsync();

        var request = new TaskAssignmentRequest
        {
            ProcessId = process.Id,
            TaskId = task.Id,
            GroupId = process.GroupId,
            OfferedToUserId = recipient.UserId,
            DistanceInMeters = recipient.DistanceInMeters,
            IsSimulatedLocation = recipient.IsSimulated,
            SequenceNumber = 1,
            RequestStatus = RequestPending,
            OfferedAt = now,
            ResponseDeadline = now.AddMinutes(timeoutMinutes)
        };
        db.TaskAssignmentRequests.Add(request);
        await db.SaveChangesAsync();

        process.CurrentMemberUserId = recipient.UserId;
        process.CurrentRequestId = request.Id;
        process.OffersSent = 1;

        QueueOfferNotification(db, task, request, recipient);
        await db.SaveChangesAsync();

        return new AssignmentStartResult(
            true,
            $"Nearest-member assignment started. The task was offered to {recipient.Name} " +
            $"({FormatDistance(recipient.DistanceInMeters)} away) — they have {timeoutMinutes} minute(s) to respond.",
            process, request, recipient);
    }

    // ------------------------------------------------------------
    // OFFER ALERT RETRACTION — "only the CURRENT recipient sees the
    // offer" (spec §4). The moment an offer leaves Pending (accepted,
    // declined, timed out, cancelled) its alert rows are removed from
    // Notifications, so a member who missed the task stops seeing any
    // notification for it. The honest history remains in
    // TaskAssignmentRequests (creator/admin status card) — only the
    // transient alert disappears.
    // ------------------------------------------------------------
    private static async Task RetractOfferNotificationsAsync(
        TodoSmartAlertsContext db, int taskId, int recipientUserId)
    {
        await db.Notifications
            .Where(n => n.TaskId == taskId &&
                        n.UserId == recipientUserId &&
                        n.Type == NotificationOfferType)
            .ExecuteDeleteAsync();
    }

    /// <summary>
    /// Cancels every OTHER pending process for the task, together with its
    /// pending offers, so at most one assignment chain can ever be live.
    /// </summary>
    private static async Task CancelOtherPendingProcessesAsync(
        TodoSmartAlertsContext db, int taskId, int keepProcessId, DateTime now)
    {
        var otherProcessIds = await db.TaskAssignmentProcesses
            .Where(p => p.TaskId == taskId && p.Id != keepProcessId && p.ProcessStatus == ProcessPending)
            .Select(p => p.Id)
            .ToListAsync();

        if (otherProcessIds.Count == 0) return;

        var pendingOffers = await db.TaskAssignmentRequests
            .Where(r => otherProcessIds.Contains(r.ProcessId) && r.RequestStatus == RequestPending)
            .Select(r => new { r.TaskId, r.OfferedToUserId })
            .ToListAsync();

        await db.TaskAssignmentRequests
            .Where(r => otherProcessIds.Contains(r.ProcessId) && r.RequestStatus == RequestPending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RequestStatus, RequestCancelled)
                .SetProperty(r => r.RespondedAt, now));

        await db.TaskAssignmentProcesses
            .Where(p => otherProcessIds.Contains(p.Id) && p.ProcessStatus == ProcessPending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ProcessStatus, ProcessCancelled)
                .SetProperty(p => p.CompletedAt, now)
                .SetProperty(p => p.CancelReason, "Task was assigned to another member")
                .SetProperty(p => p.CurrentMemberUserId, (int?)null)
                .SetProperty(p => p.CurrentRequestId, (int?)null));

        foreach (var offer in pendingOffers)
        {
            await RetractOfferNotificationsAsync(db, offer.TaskId, offer.OfferedToUserId);
        }
    }

    private static void QueueOfferNotification(
        TodoSmartAlertsContext db, TodoTask task, TaskAssignmentRequest request, AssignmentCandidate recipient)
    {
        // ONE notification, to the ONE selected member. Never group-wide.
        db.Notifications.Add(new Notification
        {
            TaskId = task.Id,
            UserId = recipient.UserId,
            SenderId = null,
            Type = NotificationOfferType,
            Message =
                "A group task has been offered to you because you are the nearest available member to its destination. " +
                $"\"{task.Title}\" is {FormatDistance(recipient.DistanceInMeters)} away — respond before " +
                request.ResponseDeadline.ToString("HH:mm") + ".",
            IsRead = false,
            SentAt = AppClock.Now
        });
    }

    // ============================================================
    // ACCEPT (spec §3 step 2) — the accepting member becomes the
    // ONLY assignee; nobody else is contacted afterwards.
    // ============================================================
    public async Task<AssignmentActionResult> AcceptAsync(TodoSmartAlertsContext db, int requestId, int userId)
    {
        var request = await db.TaskAssignmentRequests.AsNoTracking()
            .Include(r => r.Process)
            .Include(r => r.Process.Task)
            .FirstOrDefaultAsync(r => r.Id == requestId);

        if (request == null)
        {
            return new AssignmentActionResult(false, "Assignment request not found.", null, null);
        }

        if (request.OfferedToUserId != userId)
        {
            return new AssignmentActionResult(false, "This assignment request was not offered to you.", request, request.Process);
        }

        var membershipFailure = await MembershipFailureAsync(db, request.GroupId, userId);
        if (membershipFailure != null)
        {
            return new AssignmentActionResult(false, membershipFailure, request, request.Process);
        }

        var now = AppClock.Now;

        if (request.Process.ProcessStatus != ProcessPending)
        {
            return new AssignmentActionResult(false, "This assignment process is no longer active.", request, request.Process);
        }

        if (request.RequestStatus == RequestAccepted)
        {
            return new AssignmentActionResult(false, "You already accepted this request.", request, request.Process);
        }

        if (request.RequestStatus != RequestPending)
        {
            return new AssignmentActionResult(false, "This request is no longer active.", request, request.Process);
        }

        if (request.ResponseDeadline < now)
        {
            return new AssignmentActionResult(false, "The response window has expired; the task was moved to the next member.", request, request.Process);
        }

        await using var transaction = await db.Database.BeginTransactionAsync();

        // 1) Claim the request — the conditional update is the race gate
        //    against the timeout sweep (and a second tab / stale UI).
        var claimed = await db.TaskAssignmentRequests
            .Where(r => r.Id == requestId && r.RequestStatus == RequestPending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RequestStatus, RequestAccepted)
                .SetProperty(r => r.RespondedAt, now));

        if (claimed == 0)
        {
            await transaction.RollbackAsync();
            return new AssignmentActionResult(false, "This request is no longer active.", request, request.Process);
        }

        // 2) Claim the process — guards against a concurrent advance.
        var processClaimed = await db.TaskAssignmentProcesses
            .Where(p => p.Id == request.ProcessId &&
                        p.ProcessStatus == ProcessPending &&
                        p.CurrentRequestId == requestId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ProcessStatus, ProcessAssigned)
                .SetProperty(p => p.CompletedAt, now)
                .SetProperty(p => p.CurrentMemberUserId, userId)
                .SetProperty(p => p.CurrentRequestId, (int?)null));

        if (processClaimed == 0)
        {
            await transaction.RollbackAsync();
            return new AssignmentActionResult(false, "This assignment process is no longer active.", request, request.Process);
        }

        // 3) The task's AssignedTo column is the final atomic commit point.
        //    If an admin assigned the task manually in the meantime, this
        //    fails and everything rolls back (spec §12.16/§12.17 — never
        //    two assignees).
        var assigned = await db.Tasks
            .Where(t => t.Id == request.TaskId && t.AssignedTo == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.AssignedTo, userId)
                .SetProperty(t => t.UpdatedAt, now));

        if (assigned == 0)
        {
            await transaction.RollbackAsync();
            return new AssignmentActionResult(false, "This task has already been assigned to another member.", request, request.Process);
        }

        // Safety net: no other offer of this process may stay pending.
        await db.TaskAssignmentRequests
            .Where(r => r.ProcessId == request.ProcessId && r.Id != requestId && r.RequestStatus == RequestPending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RequestStatus, RequestCancelled)
                .SetProperty(r => r.RespondedAt, now));

        // Defensive: no other process for this task may stay live once a member
        // holds it. Otherwise a stale chain could keep offering a task that is
        // already assigned, and the creator would see the wrong state.
        await CancelOtherPendingProcessesAsync(db, request.TaskId, request.ProcessId, now);

        // The alert has served its purpose — the assignee must not keep
        // a stale "you were offered" notification.
        await RetractOfferNotificationsAsync(db, request.TaskId, userId);

        await transaction.CommitAsync();

        _logger.LogInformation(
            "Nearest-member assignment {RequestId}: user {UserId} accepted task {TaskId}.",
            requestId, userId, request.TaskId);

        return new AssignmentActionResult(true, "Task accepted — it is now assigned to you.", request, request.Process);
    }

    // ============================================================
    // DECLINE (spec §3 step 3) — record the response, then move the
    // offer to the NEXT nearest eligible member. Nothing about the
    // task itself changes (its lifecycle is untouched).
    // ============================================================
    public async Task<AssignmentActionResult> DeclineAsync(TodoSmartAlertsContext db, int requestId, int userId)
    {
        var request = await db.TaskAssignmentRequests.AsNoTracking()
            .Include(r => r.Process)
            .Include(r => r.Process.Task)
            .FirstOrDefaultAsync(r => r.Id == requestId);

        if (request == null)
        {
            return new AssignmentActionResult(false, "Assignment request not found.", null, null);
        }

        if (request.OfferedToUserId != userId)
        {
            return new AssignmentActionResult(false, "This assignment request was not offered to you.", request, request.Process);
        }

        var membershipFailure = await MembershipFailureAsync(db, request.GroupId, userId);
        if (membershipFailure != null)
        {
            return new AssignmentActionResult(false, membershipFailure, request, request.Process);
        }

        var now = AppClock.Now;

        if (request.RequestStatus == RequestDeclined)
        {
            return new AssignmentActionResult(false, "You already declined this request.", request, request.Process);
        }

        if (request.RequestStatus != RequestPending)
        {
            return new AssignmentActionResult(false, "This request is no longer active.", request, request.Process);
        }

        // A decline arriving after the deadline is recorded as a timeout —
        // the outcome (advance to the next member) is the same, and the
        // history stays honest about what actually happened.
        var arrivedAfterDeadline = request.ResponseDeadline < now;
        var finalStatus = arrivedAfterDeadline ? RequestTimedOut : RequestDeclined;

        await using var transaction = await db.Database.BeginTransactionAsync();

        var updated = await db.TaskAssignmentRequests
            .Where(r => r.Id == requestId && r.RequestStatus == RequestPending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RequestStatus, finalStatus)
                .SetProperty(r => r.RespondedAt, now));

        if (updated == 0)
        {
            await transaction.RollbackAsync();
            return new AssignmentActionResult(false, "This request is no longer active.", request, request.Process);
        }

        // The missed member must not keep seeing the offer alert.
        await RetractOfferNotificationsAsync(db, request.TaskId, request.OfferedToUserId);

        var advance = await AdvanceAsync(db, request.ProcessId, requestId, AppClock.Now);

        if (!advance.Moved && !advance.Exhausted)
        {
            // Another writer advanced concurrently; nothing to do.
            await transaction.RollbackAsync();
            return new AssignmentActionResult(false, "This assignment process was already updated elsewhere.", request, request.Process);
        }

        await transaction.CommitAsync();

        return new AssignmentActionResult(
            true,
            arrivedAfterDeadline
                ? advance.Message
                : $"Request declined. {advance.Message}",
            request, request.Process);
    }

    // ============================================================
    // ADVANCE — offer the task to the NEXT nearest eligible member.
    // Caller owns an active transaction. The conditional update on
    // (ProcessStatus == Pending && CurrentRequestId == previous) is
    // what makes "two requests advance simultaneously" safe
    // (spec §12.5): the loser affects 0 rows and rolls back.
    // ============================================================
    private async Task<(bool Moved, bool Exhausted, string Message)> AdvanceAsync(
        TodoSmartAlertsContext db, int processId, int previousRequestId, DateTime now)
    {
        // Deliberately AsNoTracking + ExecuteUpdate-only writes: this method
        // may run inside a DbContext that already holds tracked rows from
        // earlier service calls (tests, long-lived scopes), and ExecuteUpdate
        // bypasses the change tracker — a tracked snapshot would make the
        // CurrentRequestId guard below compare against a stale value.
        var process = await db.TaskAssignmentProcesses.AsNoTracking()
            .Include(p => p.Task)
            .FirstOrDefaultAsync(p => p.Id == processId);

        if (process == null ||
            process.ProcessStatus != ProcessPending ||
            process.CurrentRequestId != previousRequestId)
        {
            return (false, false, "Assignment process already advanced elsewhere.");
        }

        var task = process.Task;

        // Lifecycle guards — the offer must die with the task.
        if (task == null)
        {
            return (false, true, "Task no longer exists.");
        }

        if (task.AssignedTo != null ||
            TerminalTaskStatuses.Contains(task.Status ?? "", StringComparer.OrdinalIgnoreCase))
        {
            await db.TaskAssignmentProcesses
                .Where(p => p.Id == processId && p.ProcessStatus == ProcessPending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.ProcessStatus, ProcessCancelled)
                    .SetProperty(p => p.CompletedAt, now)
                    .SetProperty(p => p.CancelReason, "Task is no longer available or already assigned")
                    .SetProperty(p => p.CurrentMemberUserId, (int?)null)
                    .SetProperty(p => p.CurrentRequestId, (int?)null));

            var cancelledOffersA = await db.TaskAssignmentRequests
                .Where(r => r.ProcessId == processId && r.RequestStatus == RequestPending)
                .Select(r => new { r.TaskId, r.OfferedToUserId })
                .ToListAsync();

            await db.TaskAssignmentRequests
                .Where(r => r.ProcessId == processId && r.RequestStatus == RequestPending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.RequestStatus, RequestCancelled)
                    .SetProperty(r => r.RespondedAt, now));

            foreach (var offer in cancelledOffersA)
            {
                await RetractOfferNotificationsAsync(db, offer.TaskId, offer.OfferedToUserId);
            }

            return (false, true, "The task is no longer available, so the assignment was cancelled.");
        }

        // Everyone already offered in THIS process is out (a member never
        // receives the same assignment request twice — spec §3 step 3).
        var offeredUserIds = await db.TaskAssignmentRequests
            .Where(r => r.ProcessId == processId)
            .Select(r => r.OfferedToUserId)
            .ToListAsync();

        var exclude = new HashSet<int>(offeredUserIds);
        var candidates = await ComputeCandidatesAsync(db, task, exclude, now);

        if (candidates.Count == 0)
        {
            // Exhausted (spec §8): stop, keep the task, notify ONLY the
            // creator/admin so they can assign manually or restart.
            await db.TaskAssignmentProcesses
                .Where(p => p.Id == processId && p.ProcessStatus == ProcessPending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.ProcessStatus, ProcessExhausted)
                    .SetProperty(p => p.CompletedAt, now)
                    .SetProperty(p => p.CancelReason, "All eligible members declined or timed out")
                    .SetProperty(p => p.CurrentMemberUserId, (int?)null)
                    .SetProperty(p => p.CurrentRequestId, (int?)null));

            var cancelledOffersB = await db.TaskAssignmentRequests
                .Where(r => r.ProcessId == processId && r.RequestStatus == RequestPending)
                .Select(r => new { r.TaskId, r.OfferedToUserId })
                .ToListAsync();

            await db.TaskAssignmentRequests
                .Where(r => r.ProcessId == processId && r.RequestStatus == RequestPending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.RequestStatus, RequestCancelled)
                    .SetProperty(r => r.RespondedAt, now));

            foreach (var offer in cancelledOffersB)
            {
                await RetractOfferNotificationsAsync(db, offer.TaskId, offer.OfferedToUserId);
            }

            db.Notifications.Add(new Notification
            {
                TaskId = task.Id,
                UserId = process.CreatedBy,
                SenderId = null,
                Type = NotificationExhaustedType,
                Message = "No available group member accepted this task. " +
                          "You can manually assign it or restart the nearest-member assignment process.",
                IsRead = false,
                SentAt = now
            });

            await db.SaveChangesAsync();
            return (false, true, "No eligible members remain — the assignment was marked Exhausted and the creator was notified.");
        }

        var recipient = candidates[0];
        var request = new TaskAssignmentRequest
        {
            ProcessId = processId,
            TaskId = task.Id,
            GroupId = process.GroupId,
            OfferedToUserId = recipient.UserId,
            DistanceInMeters = recipient.DistanceInMeters,
            IsSimulatedLocation = recipient.IsSimulated,
            SequenceNumber = process.OffersSent + 1,
            RequestStatus = RequestPending,
            OfferedAt = now,
            ResponseDeadline = now.AddMinutes(process.ResponseTimeoutMinutes)
        };
        db.TaskAssignmentRequests.Add(request);
        await db.SaveChangesAsync();

        // Claim token: only one concurrent advance may flip CurrentRequestId.
        var claimed = await db.TaskAssignmentProcesses
            .Where(p => p.Id == processId &&
                        p.ProcessStatus == ProcessPending &&
                        p.CurrentRequestId == previousRequestId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.CurrentRequestId, request.Id)
                .SetProperty(p => p.CurrentMemberUserId, recipient.UserId)
                .SetProperty(p => p.OffersSent, process.OffersSent + 1));

        if (claimed == 0)
        {
            return (false, false, "Assignment process already advanced elsewhere.");
        }

        QueueOfferNotification(db, task, request, recipient);
        await db.SaveChangesAsync();

        return (true, false,
            $"The task was offered to {recipient.Name} ({FormatDistance(recipient.DistanceInMeters)} away), " +
            $"who has {process.ResponseTimeoutMinutes} minute(s) to respond.");
    }

    // ============================================================
    // CANCELLATION HELPERS
    // ============================================================
    private static async Task CancelInternalAsync(
        TodoSmartAlertsContext db, TaskAssignmentProcess process, DateTime now, string reason)
    {
        process.ProcessStatus = ProcessCancelled;
        process.CompletedAt = now;
        process.CancelReason = reason;
        process.CurrentMemberUserId = null;
        process.CurrentRequestId = null;

        var cancelledOffers = await db.TaskAssignmentRequests
            .Where(r => r.ProcessId == process.Id && r.RequestStatus == RequestPending)
            .Select(r => new { r.TaskId, r.OfferedToUserId })
            .ToListAsync();

        await db.TaskAssignmentRequests
            .Where(r => r.ProcessId == process.Id && r.RequestStatus == RequestPending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RequestStatus, RequestCancelled)
                .SetProperty(r => r.RespondedAt, now));

        foreach (var offer in cancelledOffers)
        {
            await RetractOfferNotificationsAsync(db, offer.TaskId, offer.OfferedToUserId);
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Cancels the active process for a task, if any. Called when the task
    /// is edited (destination changed), manually assigned, or otherwise
    /// taken out of the sequential flow (spec §12.10/§12.16/§12.20).
    /// Safe to call unconditionally — no process means no-op.
    /// </summary>
    public async Task<bool> CancelActiveForTaskAsync(TodoSmartAlertsContext db, int taskId, string reason)
    {
        var active = await db.TaskAssignmentProcesses
            .FirstOrDefaultAsync(p => p.TaskId == taskId && p.ProcessStatus == ProcessPending);

        if (active == null) return false;

        await CancelInternalAsync(db, active, AppClock.Now, reason);
        return true;
    }

    // ============================================================
    // PERMISSIONS
    // ============================================================
    /// <summary>
    /// Task creator OR a group admin (GroupMembers.Role == "Admin") OR the
    /// group owner may manage assignment for a task. Matches how the rest
    /// of the API treats group management permissions.
    /// </summary>
    public static async Task<(bool Allowed, string? Reason)> CanManageAsync(
        TodoSmartAlertsContext db, TodoTask task, int userId)
    {
        if (task.CreatedBy == userId) return (true, null);
        if (!task.GroupId.HasValue) return (false, "Only the task creator can manage assignment of this task.");

        var nowPkt = AppClock.Now;

        var isAdmin = await db.GroupMembers.AsNoTracking()
            .Where(m => m.GroupId == task.GroupId.Value &&
                        m.UserId == userId &&
                        m.Role == "Admin")
            .WhereLive(nowPkt)
            .AnyAsync();

        if (isAdmin) return (true, null);

        var isGroupOwner = await db.GroupsUsers.AsNoTracking()
            .AnyAsync(g => g.Id == task.GroupId.Value && g.CreatedBy == userId);

        return isGroupOwner
            ? (true, null)
            : ((bool Allowed, string? Reason))(false, "Only the task creator or a group admin can manage assignment of this task.");
    }

    /// <summary>Active registered membership check used on every protected operation (spec §13).</summary>
    public static async Task<string?> MembershipFailureAsync(TodoSmartAlertsContext db, int groupId, int userId)
    {
        var nowPkt = AppClock.Now;

        var isMember = await db.GroupMembers.AsNoTracking()
            .Where(m => m.GroupId == groupId &&
                        m.UserId == userId &&
                        m.User != null &&
                        m.User.IsActive == true)
            .WhereLive(nowPkt)
            .AnyAsync();

        return isMember ? null : "You are no longer an active member of this group.";
    }

    /// <summary>
    /// Picks the process the status card should show. Once a member holds the
    /// task, the process that assigned it is the truth. Otherwise show the
    /// live (Pending) process, falling back to the newest one.
    /// </summary>
    private static TaskAssignmentProcess? SelectDisplayedProcess(
        IReadOnlyList<TaskAssignmentProcess> newestFirst, int? assignedTo)
    {
        if (assignedTo.HasValue)
        {
            return newestFirst.FirstOrDefault(p => p.ProcessStatus == ProcessAssigned)
                   ?? newestFirst.FirstOrDefault();
        }

        return newestFirst.FirstOrDefault(p => p.ProcessStatus == ProcessPending)
               ?? newestFirst.FirstOrDefault();
    }

    // ============================================================
    // READ MODELS (spec §10 GET endpoints)
    // ============================================================
    public async Task<(bool Found, bool Allowed, object? Status)> GetStatusAsync(
        TodoSmartAlertsContext db, int taskId, int userId)
    {
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Group)
            .FirstOrDefaultAsync(t => t.Id == taskId);

        if (task == null) return (false, false, null);

        // Every process for this task, newest first. Which one is SHOWN is decided
        // below, not by "newest wins": a later attempt must never hide the
        // outcome that actually assigned the task.
        var processes = await db.TaskAssignmentProcesses.AsNoTracking()
            .Include(p => p.Requests)
            .Where(p => p.TaskId == taskId)
            .OrderByDescending(p => p.StartedAt)
            .ThenByDescending(p => p.Id)
            .ToListAsync();

        var process = SelectDisplayedProcess(processes, task.AssignedTo);

        string? assignedToName = null;
        if (task.AssignedTo.HasValue)
        {
            var assignee = await db.Users.AsNoTracking()
                .Where(u => u.Id == task.AssignedTo.Value)
                .Select(u => new { u.FirstName, u.LastName })
                .FirstOrDefaultAsync();
            assignedToName = assignee == null ? null : $"{assignee.FirstName} {assignee.LastName}".Trim();
        }

        var (canManage, _) = await CanManageAsync(db, task, userId);
        var isTaskCreator = task.CreatedBy == userId;
        var isCurrentRecipient = process != null && process.CurrentMemberUserId == userId;

        if (!canManage && !isCurrentRecipient)
        {
            // Private by default: other members never see individual offers
            // (spec §4.8) — only that an assignment is/was in progress.
            return (true, false, new
            {
                taskId,
                processStatus = process?.ProcessStatus,
                isCurrentRecipient = false,
                canManage = false,
                isTaskCreator = false,
                message = process == null
                    ? "No nearest-member assignment has been started for this task."
                    : "Assignment history is visible only to the task creator, group admins, and the current recipient."
            });
        }

        if (process == null)
        {
            return (true, true, new
            {
                taskId,
                processStatus = (string?)null,
                canManage,
                isTaskCreator,
                isCurrentRecipient,
                assignedToUserId = task.AssignedTo,
                assignedToName,
                message = "No nearest-member assignment has been started for this task."
            });
        }

        var requests = process.Requests
            .OrderBy(r => r.SequenceNumber)
            .ThenBy(r => r.Id)
            .ToList();

        var names = await db.Users.AsNoTracking()
            .Where(u => requests.Select(r => r.OfferedToUserId).Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());

        var currentRequest = requests.FirstOrDefault(r => r.Id == process.CurrentRequestId);

        object status = new
        {
            taskId,
            processId = process.Id,
            processStatus = process.ProcessStatus,
            assignedToUserId = task.AssignedTo,
            assignedToName,
            cancelReason = process.CancelReason,
            responseTimeoutMinutes = process.ResponseTimeoutMinutes,
            startedAt = process.StartedAt,
            completedAt = process.CompletedAt,
            canManage,
            isTaskCreator,
            isCurrentRecipient,
            task = new
            {
                title = task.Title,
                groupId = task.GroupId,
                groupName = task.Group?.Name,
                latitude = task.Latitude,
                longitude = task.Longitude,
                assignedTo = task.AssignedTo
            },
            currentRecipient = currentRequest == null ? null : new
            {
                requestId = currentRequest.Id,
                userId = currentRequest.OfferedToUserId,
                name = names.GetValueOrDefault(currentRequest.OfferedToUserId, "Member"),
                distanceInMeters = currentRequest.DistanceInMeters,
                isSimulatedLocation = currentRequest.IsSimulatedLocation,
                requestStatus = currentRequest.RequestStatus,
                offeredAt = currentRequest.OfferedAt,
                responseDeadline = currentRequest.ResponseDeadline
            },
            offers = requests.Select(r => new
            {
                requestId = r.Id,
                sequenceNumber = r.SequenceNumber,
                userId = r.OfferedToUserId,
                name = names.GetValueOrDefault(r.OfferedToUserId, "Member"),
                distanceInMeters = r.DistanceInMeters,
                isSimulatedLocation = r.IsSimulatedLocation,
                requestStatus = r.RequestStatus,
                offeredAt = r.OfferedAt,
                responseDeadline = r.ResponseDeadline,
                respondedAt = r.RespondedAt
            })
        };

        return (true, true, status);
    }

    public async Task<object?> GetMyRequestsAsync(TodoSmartAlertsContext db, int userId, bool activeOnly)
    {
        var query = db.TaskAssignmentRequests.AsNoTracking()
            .Include(r => r.Process)
            .Include(r => r.Process.Task)
            .Include(r => r.Process.Task.Group)
            .Where(r => r.OfferedToUserId == userId);

        if (activeOnly)
        {
            query = query.Where(r => r.RequestStatus == RequestPending &&
                                     r.Process.ProcessStatus == ProcessPending);
        }

        var rows = await query
            .OrderByDescending(r => r.OfferedAt)
            .ThenByDescending(r => r.Id)
            .Take(100)
            .ToListAsync();

        return rows.Select(r => new
        {
            requestId = r.Id,
            taskId = r.TaskId,
            taskTitle = r.Process.Task?.Title,
            description = r.Process.Task?.Description,
            groupId = r.GroupId,
            groupName = r.Process.Task?.Group?.Name,
            destinationName = r.Process.Task?.DestinationName,
            latitude = r.Process.Task?.Latitude,
            longitude = r.Process.Task?.Longitude,
            distanceInMeters = r.DistanceInMeters,
            isSimulatedLocation = r.IsSimulatedLocation,
            sequenceNumber = r.SequenceNumber,
            requestStatus = r.RequestStatus,
            processStatus = r.Process.ProcessStatus,
            offeredAt = r.OfferedAt,
            responseDeadline = r.ResponseDeadline,
            respondedAt = r.RespondedAt
        }).ToList();
    }

    // ============================================================
    // TIMEOUT SWEEP (spec §6) — called by the hosted
    // TaskAssignmentTimeoutService so deadlines are enforced by the
    // BACKEND even when every phone is offline.
    // ============================================================
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var now = AppClock.Now;
        int advanced = 0;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TodoSmartAlertsContext>();

        // 1) Cancel active processes whose task became pointless:
        //    manually assigned (spec §12.16), completed/deleted-by-status,
        //    or no longer belonging to a group (spec §12.11).
        var stale = await db.TaskAssignmentProcesses
            .Include(p => p.Task)
            .Where(p => p.ProcessStatus == ProcessPending &&
                        (p.Task.AssignedTo != null ||
                         p.Task.GroupId == null ||
                         TerminalTaskStatuses.Contains(p.Task.Status)))
            .ToListAsync(cancellationToken);

        foreach (var process in stale)
        {
            var reason = process.Task.AssignedTo != null
                ? "Task was assigned manually during the assignment process"
                : process.Task.GroupId == null
                    ? "Task is no longer a group task"
                    : $"Task is now {process.Task.Status}";
            await CancelInternalAsync(db, process, now, reason);
            advanced++;
        }

        // 2) Expire overdue pending requests, one transaction each, then
        //    advance (spec §3 step 4 / §12.4). Persisted deadlines mean a
        //    backend restart loses nothing.
        var overdue = await db.TaskAssignmentRequests
            .Where(r => r.RequestStatus == RequestPending && r.ResponseDeadline < now)
            .Select(r => new { r.Id, r.ProcessId, r.TaskId, r.OfferedToUserId })
            .ToListAsync(cancellationToken);

        foreach (var row in overdue)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var expired = await db.TaskAssignmentRequests
                .Where(r => r.Id == row.Id &&
                            r.RequestStatus == RequestPending &&
                            r.ResponseDeadline < now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.RequestStatus, RequestTimedOut)
                    .SetProperty(r => r.RespondedAt, AppClock.Now), cancellationToken);

            if (expired == 0)
            {
                // A decline/accept raced us and won the row.
                await transaction.RollbackAsync(cancellationToken);
                continue;
            }

            // The missed member must not keep seeing the offer alert.
            await RetractOfferNotificationsAsync(db, row.TaskId, row.OfferedToUserId);

            var advance = await AdvanceAsync(db, row.ProcessId, row.Id, AppClock.Now);
            if (!advance.Moved && !advance.Exhausted)
            {
                await transaction.RollbackAsync(cancellationToken);
                continue;
            }

            await transaction.CommitAsync(cancellationToken);
            advanced++;
        }

        return advanced;
    }
}
