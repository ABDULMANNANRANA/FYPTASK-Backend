using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Claims;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class TaskController : ControllerBase
    {
        private readonly TodoSmartAlertsContext _context;

        // Recurring-task engine (Services/TaskRecurrenceService.cs).
        private readonly TaskRecurrenceService _recurrence;

        // Attachment files on disk (Services/TaskAttachmentStorage.cs).
        // Only used when a task is DELETED: the database rows are removed
        // by the TaskAttachments -> Tasks cascade, but the physical files
        // have to be deleted here or they would be orphaned.
        private readonly TaskAttachmentStorage _attachmentStorage;

        private readonly TaskDependencyService _dependencies;

        // Custom Task Privacy & Visibility Management: the single
        // widening check reused by GetTaskById and GetTaskComments.
        private readonly TaskVisibilityAccess _taskVisibility;

        public TaskController(
            TodoSmartAlertsContext context,
            TaskRecurrenceService recurrence,
            TaskAttachmentStorage attachmentStorage,
            TaskDependencyService dependencies,
            TaskVisibilityAccess taskVisibility)
        {
            _context = context;
            _recurrence = recurrence;
            _attachmentStorage = attachmentStorage;
            _dependencies = dependencies;
            _taskVisibility = taskVisibility;
        }

        private int? GetCurrentUserId()
        {
            var claim =
                User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? User.FindFirstValue("UserId");

            if (int.TryParse(claim, out int userId))
            {
                return userId;
            }

            return null;
        }

        [HttpPost("{id}/done")]
        public async Task<IActionResult> MarkDone(int id)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool canCompleteTask =
                    task.AssignedTo == userId.Value ||
                    (task.AssignedTo == null && task.CreatedBy == userId.Value);

                // A member mentioned on an unassigned normal group task may
                // run its demo trip and complete that task at simulated arrival.
                // Group-arrival completion remains creator-only and is still
                // guarded below by all required real/demo arrivals.
                if (!canCompleteTask && !task.IsGroupArrival && task.AssignedTo == null && task.GroupId != null)
                {
                    canCompleteTask = await _context.TaskMentions.AnyAsync(mention =>
                        mention.TaskId == task.Id && mention.MentionedUserId == userId.Value);
                }

                if (!canCompleteTask)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                // ============================================================
                // RECURRING TASK — CONCURRENCY GUARD
                //
                // A recurring occurrence is completed inside a serializable
                // transaction that first takes an update lock on this one
                // Tasks row. Two simultaneous "done" requests are therefore
                // serialised: the second one blocks on the lock, then
                // re-reads the row, finds Status = "Done" and returns the
                // existing answer WITHOUT generating a second occurrence.
                //
                // Arrival tasks keep their own transaction below and can
                // never be recurring (the create/edit endpoints refuse it).
                // ============================================================
                await using var recurrenceTransaction = task.RecurrenceSeriesId.HasValue && !task.IsGroupArrival
                    ? await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable)
                    : null;

                if (recurrenceTransaction != null)
                {
                    // SQL Server: take the row lock before re-reading. Any
                    // other provider (used by the verification harness) just
                    // relies on the unique index, so the statement is skipped
                    // instead of failing on provider-specific syntax.
                    if (_context.Database.IsSqlServer())
                    {
                        await _context.Database.ExecuteSqlRawAsync(
                            "SELECT 1 FROM dbo.Tasks WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {0}",
                            task.Id);
                    }

                    // Pick up anything the other request may have committed
                    // while we were waiting for the lock.
                    await _context.Entry(task).ReloadAsync();
                }

                await using var arrivalCompletionTransaction = task.IsGroupArrival
                    ? await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable)
                    : null;
                var completedUsingDemo = false;

                if (task.IsGroupArrival)
                {
                    var requiredCount = await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id);
                    var arrivedCount = await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id && m.HasArrived);
                    var demoTripExists = await _context.TaskDemoTrips.AnyAsync(d => d.TaskId == task.Id);
                    var demoArrivedCount = demoTripExists
                        ? await _context.TaskRequiredMembers.CountAsync(required =>
                            required.TaskId == task.Id &&
                            _context.TaskDemoTripMembers.Any(simulated =>
                                simulated.TaskId == task.Id &&
                                simulated.UserId == required.UserId &&
                                simulated.HasArrived))
                        : 0;
                    var allRealMembersArrived = requiredCount > 0 && arrivedCount == requiredCount;
                    var allDemoMembersArrived = demoTripExists && requiredCount > 0 && demoArrivedCount == requiredCount;
                    completedUsingDemo = !allRealMembersArrived && allDemoMembersArrived;

                    if (!allRealMembersArrived && !allDemoMembersArrived)
                    {
                        return Conflict(new
                        {
                            success = false,
                            message = "This arrival task can only be marked Done after every required member has arrived in the real trip or the demo trip.",
                            data = new { arrivedCount, demoArrivedCount, requiredCount }
                        });
                    }

                }

                if (task.Status == "Done")
                {
                    return Ok(new
                    {
                        success = true,
                        message = "Task is already marked as done.",
                        taskId = task.Id,
                        status = task.Status
                    });
                }

                // Task 4: a blocked task cannot be completed — every
                // prerequisite must be *effectively* Done (recursive:
                // a prerequisite stored as Done whose own prerequisites
                // were reopened does not count). This is the single
                // completion choke point (personal + group), so the
                // rule holds however the request arrived.
                var dependencyInfo = await _dependencies.GetInfoAsync(
                    task.Id, false, HttpContext.RequestAborted);
                if (dependencyInfo.IsBlocked)
                {
                    return Conflict(new
                    {
                        success = false,
                        message = $"Cannot complete this task. First complete: {string.Join(", ", dependencyInfo.IncompleteTitles)}.",
                        isBlocked = true,
                        blockedReason = dependencyInfo.BlockedReason,
                        incompleteDependencies = dependencyInfo.IncompleteDependencies
                    });
                }

                task.Status = "Done";
                task.UpdatedAt = AppClock.Now;
                if (task.IsGroupArrival)
                {
                    await _context.TaskDemoTrips.Where(d => d.TaskId == task.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsRunning, false));
                }

                var doneBy = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == userId.Value);

                var doneByName = doneBy != null
                    ? ($"{doneBy.FirstName} {doneBy.LastName}").Trim()
                    : "Someone";

                var doneReceivers = new List<int>();

                if (task.GroupId != null)
                {
                    doneReceivers = await _context.GroupMembers
                        .Where(m =>
                            m.GroupId == task.GroupId.Value &&
                            m.UserId != null &&
                            m.UserId != userId.Value)
                        .Select(m => m.UserId!.Value)
                        .Distinct()
                        .ToListAsync();
                }
                else
                {
                    int? otherParty =
                        task.CreatedBy != userId.Value
                            ? task.CreatedBy
                            : task.AssignedTo;

                    if (
                        otherParty != null &&
                        otherParty != userId.Value)
                    {
                        doneReceivers.Add(otherParty.Value);
                    }
                }

                var forwardedDelivery = await _context.ForwardedTasks
                    .Where(f =>
                        f.OriginalTaskId == task.Id &&
                        f.ForwardedTo == userId.Value)
                    .OrderByDescending(f => f.ForwardedAt)
                    .FirstOrDefaultAsync();

                int? originalTaskIdForForwarder = null;

                if (forwardedDelivery != null)
                {

                    originalTaskIdForForwarder = await _context.ForwardedTasks
                        .Where(f =>
                            f.ForwardedBy == forwardedDelivery.ForwardedBy &&
                            f.ForwardedTo == forwardedDelivery.ForwardedTo &&
                            f.Id < forwardedDelivery.Id &&
                            f.OriginalTaskId != task.Id)
                        .OrderByDescending(f => f.Id)
                        .Select(f => (int?)f.OriginalTaskId)
                        .FirstOrDefaultAsync();

                    if (
                        forwardedDelivery.ForwardedBy != userId.Value &&
                        !doneReceivers.Contains(forwardedDelivery.ForwardedBy))
                    {
                        doneReceivers.Add(forwardedDelivery.ForwardedBy);
                    }
                }

                if (doneReceivers.Count == 0)
                {
                    doneReceivers.Add(userId.Value);
                }

                foreach (var receiverId in doneReceivers)
                {

                    bool receiverIsForwarder =
                        forwardedDelivery != null &&
                        receiverId == forwardedDelivery.ForwardedBy &&
                        receiverId != userId.Value;

                    _context.Notifications.Add(new Notification
                    {
                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
                            ? originalTaskIdForForwarder.Value
                            : task.Id,
                        UserId = receiverId,
                        SenderId = userId.Value,
                        Type = "TaskDone",
                        Message = receiverId == userId.Value
                            ? $"You completed the task \"{task.Title}\"."
                            : $"{doneByName} completed the task \"{task.Title}\".",
                        IsRead = false,
                        SentAt = AppClock.Now
                    });
                }

                await _context.SaveChangesAsync();

                // ============================================================
                // RECURRING TASK — NEXT OCCURRENCE
                //
                // Only reached when this task actually belongs to a series
                // (RecurrenceSeriesId is set), and only after the completion
                // itself has been persisted. The service recalculates the
                // next date from the rule, refuses to create anything for a
                // stopped series, and is protected against duplicates by the
                // unique index UX_Tasks_Recurrence_Occurrence.
                // ============================================================
                Models.Task? nextOccurrence = null;

                if (recurrenceTransaction != null)
                {
                    nextOccurrence = await _recurrence.GenerateNextOccurrenceAsync(
                        task, HttpContext.RequestAborted);
                }

                if (forwardedDelivery != null)
                {
                    await PropagateForwardedCompletionAsync(task, forwardedDelivery);
                }

                if (recurrenceTransaction != null)
                {
                    await recurrenceTransaction.CommitAsync();
                }

                if (arrivalCompletionTransaction != null)
                {
                    await arrivalCompletionTransaction.CommitAsync();
                }

                // Task 4 (optional notifications): tell owners of
                // dependents that this completion unblocked. Best
                // effort only — never fail a completed task over a
                // notification.
                try
                {
                    await _dependencies.NotifyUnblockedDependentsAsync(
                        task.Id, userId.Value, HttpContext.RequestAborted);
                }
                catch (Exception notifyError)
                {
                    Console.WriteLine("TaskUnblocked notification failed: " + notifyError.Message);
                }

                return Ok(new
                {
                    success = true,
                    message = nextOccurrence == null
                        ? "Task marked as done successfully."
                        : "Task marked as done and the next occurrence was scheduled.",
                    taskId = task.Id,
                    status = task.Status,
                    completedUsingDemo,

                    // Additive fields: existing clients simply ignore them.
                    nextOccurrence = nextOccurrence == null ? null : new
                    {
                        id = nextOccurrence.Id,
                        dueDate = nextOccurrence.DueDate,
                        dueTime = nextOccurrence.DueTime,
                        status = nextOccurrence.Status,
                        title = nextOccurrence.Title
                    }
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        /// <summary>
        /// Walks back through a chain of forwarded copies after a copy is
        /// completed. A sender's task is completed only when every direct
        /// copy has completed; once that parent is complete, the same rule
        /// is checked for its own sender.
        /// </summary>
        private async System.Threading.Tasks.Task PropagateForwardedCompletionAsync(
            Models.Task completedCopy,
            ForwardedTask completedCopyDelivery)
        {
            var currentCopy = completedCopy;
            var currentDelivery = completedCopyDelivery;
            var visitedTaskIds = new HashSet<int> { completedCopy.Id };

            while (true)
            {
                var parentDelivery = await _context.ForwardedTasks
                    .Where(delivery =>
                        delivery.ForwardedBy == currentDelivery.ForwardedBy &&
                        delivery.ForwardedTo == currentDelivery.ForwardedTo &&
                        delivery.Id < currentDelivery.Id &&
                        delivery.OriginalTaskId != currentCopy.Id)
                    .OrderByDescending(delivery => delivery.Id)
                    .FirstOrDefaultAsync();

                if (parentDelivery == null)
                {
                    return;
                }

                var parentTask = await _context.Tasks
                    .FirstOrDefaultAsync(candidate => candidate.Id == parentDelivery.OriginalTaskId);

                if (parentTask == null || parentTask.IsGroupArrival || !visitedTaskIds.Add(parentTask.Id))
                {
                    return;
                }

                // The copy's Done status is saved before this method runs, so
                // this count reflects concurrent completions as well as this one.
                var pendingCopyCount = await _context.ForwardedTasks
                    .Where(delivery =>
                        delivery.OriginalTaskId == parentTask.Id &&
                        delivery.ForwardedBy == currentDelivery.ForwardedBy)
                    .CountAsync(parentDeliveryRow => !_context.ForwardedTasks.Any(copyDelivery =>
                        copyDelivery.ForwardedBy == parentDeliveryRow.ForwardedBy &&
                        copyDelivery.ForwardedTo == parentDeliveryRow.ForwardedTo &&
                        copyDelivery.Id > parentDeliveryRow.Id &&
                        _context.Tasks.Any(copyTask =>
                            copyTask.Id == copyDelivery.OriginalTaskId &&
                            copyTask.CreatedBy == parentDeliveryRow.ForwardedTo &&
                            copyTask.AssignedTo == parentDeliveryRow.ForwardedTo &&
                            copyTask.Status == "Done")));

                if (pendingCopyCount > 0)
                {
                    return;
                }

                // Task 4: forwarded-copy propagation must not complete
                // a blocked parent task either. Stop quietly here;
                // the normal blocked rules (and messages) apply when
                // the parent is completed through the regular path.
                var parentDependencyInfo = await _dependencies.GetInfoAsync(parentTask.Id);
                if (parentDependencyInfo.IsBlocked)
                {
                    return;
                }

                if (!string.Equals(parentTask.Status, "Done", StringComparison.OrdinalIgnoreCase))
                {
                    parentTask.Status = "Done";
                    parentTask.UpdatedAt = AppClock.Now;
                    await _context.SaveChangesAsync();
                }

                currentCopy = parentTask;
                currentDelivery = await _context.ForwardedTasks
                    .Where(delivery =>
                        delivery.OriginalTaskId == currentCopy.Id &&
                        delivery.ForwardedTo == currentCopy.CreatedBy)
                    .OrderByDescending(delivery => delivery.Id)
                    .FirstOrDefaultAsync();

                if (currentDelivery == null)
                {
                    return;
                }
            }
        }

        [HttpGet("groups")]
        public async Task<IActionResult> GetGroups()
        {
            try
            {

                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                // Temporary members disappear from every list the moment
                // their 24 hours are up, including the badge count on the
                // groups screen.
                var nowPkt = AppClock.Now;

                var groups = await _context.GroupsUsers
                    .Where(g => g.CreatedBy == userId.Value ||
                                g.GroupMembers.Any(m => m.UserId == userId.Value))
                    .Include(g => g.GroupMembers)
                    .ThenInclude(m => m.User)
                    .Select(g => new
                    {
                        id = g.Id,
                        name = g.Name,
                        createdBy = g.CreatedBy,
                        createdAt = g.CreatedAt,
                        memberCount = g.GroupMembers.Count(m =>
                            !m.IsTemporary ||
                            (m.ExpiresAtUtc != null && m.ExpiresAtUtc > nowPkt)),
                        members = g.GroupMembers
                        .Where(m =>
                            !m.IsTemporary ||
                            (m.ExpiresAtUtc != null && m.ExpiresAtUtc > nowPkt))
                        .Select(m => new
                        {
                            id = m.Id,
                            displayName = m.User != null
                                ? (!string.IsNullOrWhiteSpace(m.Name)
                                    ? m.Name
                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
                                : m.Name,
                            name = m.User != null
                                ? (!string.IsNullOrWhiteSpace(m.Name)
                                    ? m.Name
                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
                                : m.Name,
                            phone = m.User != null ? m.User.PhoneNumber : m.Phone,
                            role = m.Role,
                            userId = m.UserId,
                            isRegistered = m.UserId != null,
                            isTemporary = m.IsTemporary,
                            expiresAtUtc = m.ExpiresAtUtc
                        }).ToList()
                    })
                    .ToListAsync();

                return Ok(new { success = true, message = "Groups loaded successfully.", data = groups });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "Failed to load groups." });
            }
        }

        [HttpGet("group")]
        public async Task<IActionResult> GetGroupTasks([FromQuery] string? tab, [FromQuery] bool isTimeBased, [FromQuery] int groupId)
        {
            try
            {

                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                bool canSeeGroup = await _context.GroupsUsers.AnyAsync(g =>
                    g.Id == groupId &&
                    (g.CreatedBy == userId.Value ||
                     g.GroupMembers.Any(m => m.UserId == userId.Value)));
                if (!canSeeGroup)
                {
                    return NotFound(new { success = false, message = "Group not found." });
                }

                var today = AppClock.Today;

                // Feature 8 privacy: any task with a nearest-member assignment process
                // is PRIVATE. Only the task creator and the currently selected / assigned
                // member may see it. Everyone else (including declined, timed-out, and
                // uncontacted members) never sees it in their dashboard.
                var restrictedNearestTaskIds = await _context.TaskAssignmentProcesses.AsNoTracking()
                    .Where(p => p.GroupId == groupId &&
                                p.Task.CreatedBy != userId.Value &&
                                (p.Task.AssignedTo != null
                                    ? p.Task.AssignedTo != userId.Value
                                    : p.CurrentMemberUserId != userId.Value))
                    .Select(p => p.TaskId)
                    .Distinct()
                    .ToListAsync();

                IQueryable<Models.Task> query = _context.Tasks
                    .AsNoTracking()
                    .Where(x =>
                        x.GroupId == groupId &&
                        x.IsTimeBased == isTimeBased &&
                        x.Status != "Done" &&
                        x.Status != "Cancelled" &&
                        x.Status != "Expired" &&
                        !restrictedNearestTaskIds.Contains(x.Id));

                switch ((tab ?? "").ToLower())
                {
                    case "today":

                        query = query.Where(x =>
                            x.DueDate == today);

                        break;

                    case "pending":

                        query = query.Where(x =>
                            x.Status == "Pending" ||
                            x.Status == "Snoozed");

                        break;

                    case "upcoming":

                        query = query.Where(x =>
                            x.DueDate > today);

                        break;
                }

                var tasks = await query
                    // Task priority first (High -> Medium -> Low), then the
                    // normal chronological order inside each priority band.
                    // The CASE translates to plain SQL, so no client change is
                    // required to get the sorted list.
                    .OrderByDescending(x =>
                        x.Priority == "High" ? 3 : x.Priority == "Medium" ? 2 : 1)
                    .ThenBy(x => x.DueDate)
                    .ThenBy(x => x.DueTime)
                    .Select(x => new
                    {
                        id = x.Id,
                        title = x.Title,
                        description = x.Description,
                        dueDate = x.DueDate,
                        dueTime = x.DueTime,
                        isTimeBased = x.IsTimeBased,
                        isCompleted = x.Status == "Done",

                        // -------- task priority (personal & group) --------
                        priority = x.Priority,
                        priorityWeight = x.Priority == "High" ? 3
                            : x.Priority == "Medium" ? 2 : 1,
                        status = x.Status,
                        groupId = x.GroupId,
                        createdBy = x.CreatedBy,
                        assignedTo = x.AssignedTo,
                        createdAt = x.CreatedAt,
                        updatedAt = x.UpdatedAt,

                        // -------- recurring task flags (additive) --------
                        recurrenceSeriesId = x.RecurrenceSeriesId,
                        occurrenceDate = x.OccurrenceDate,
                        isRecurring = x.RecurrenceSeriesId != null,
                        recurrenceType = x.RecurrenceSeries == null
                            ? null
                            : x.RecurrenceSeries.RecurrenceType
                    })
                    .ToListAsync();

                // Task 4: additive blocked-state fields per task.
                var dependencyInfos = await _dependencies.GetInfosAsync(tasks.Select(t => t.id).ToList());
                var enrichedTasks = TaskDependencyService.Enrich(tasks, t => t.id, dependencyInfos);

                return Ok(new
                {
                    success = true,
                    message = "Group tasks fetched successfully.",
                    data = enrichedTasks
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("personal")]
        public async Task<IActionResult> GetPersonalTasks(
            [FromQuery] string? tab,
            [FromQuery] bool isTimeBased)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var today = AppClock.Today;

                IQueryable<Models.Task> query = _context.Tasks
                    .AsNoTracking()
                    .Where(t =>
                        t.GroupId == null &&
                        t.IsTimeBased == isTimeBased &&
                        (
                            t.AssignedTo == userId.Value ||
                            (
                                t.AssignedTo == null &&
                                t.CreatedBy == userId.Value
                            )
                        ) &&
                        t.Status != "Done" &&
                        t.Status != "Cancelled" &&
                        t.Status != "Ignored" &&
                        t.Status != "Expired");

                switch ((tab ?? "").ToLower())
                {
                    case "today":

                        query = query.Where(t =>
                            t.DueDate == today);

                        break;

                    case "pending":

                        query = query.Where(t =>
                            t.Status == "Pending" ||
                            t.Status == "Snoozed");

                        break;

                    case "upcoming":

                        query = query.Where(t =>
                            t.DueDate > today);

                        break;

                    case "":

                        break;
                }

                var tasks = await query
                    // Task priority first (High -> Medium -> Low), then the
                    // usual chronological order inside each priority band.
                    .OrderByDescending(t =>
                        t.Priority == "High" ? 3 : t.Priority == "Medium" ? 2 : 1)
                    .ThenBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,

                        title = t.Title,

                        // -------- task priority (personal & group) --------
                        priority = t.Priority,
                        priorityWeight = t.Priority == "High" ? 3
                            : t.Priority == "Medium" ? 2 : 1,

                        description = t.Description,

                        dueDate = t.DueDate,

                        dueTime = t.DueTime,

                        isTimeBased = t.IsTimeBased,

                        status = t.Status,

                        isCompleted = false,

                        groupId = t.GroupId,

                        latitude = t.Latitude,

                        longitude = t.Longitude,

                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

                        geofenceEnabled = t.GeofenceEnabled,

                        // -------- recurring task flags (additive) --------
                        recurrenceSeriesId = t.RecurrenceSeriesId,
                        occurrenceDate = t.OccurrenceDate,
                        isRecurring = t.RecurrenceSeriesId != null,
                        recurrenceType = t.RecurrenceSeries == null
                            ? null
                            : t.RecurrenceSeries.RecurrenceType,

                        isForwarded = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == t.Id &&
                            f.ForwardedTo == userId.Value),

                        forwardedByUserId = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (int?)f.ForwardedBy)
                            .FirstOrDefault(),

                        forwardedByName = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
                            .FirstOrDefault(),

                        forwardedAt = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (DateTime?)f.ForwardedAt)
                            .FirstOrDefault(),

                        hasForwards = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == t.Id &&
                            f.ForwardedBy == userId.Value),

                        forwardedToCount = _context.ForwardedTasks
                            .Count(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedBy == userId.Value),

                        forwardedDoneCount = _context.ForwardedTasks
                            .Count(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedBy == userId.Value &&
                                _context.ForwardedTasks.Any(d =>
                                    d.ForwardedBy == userId.Value &&
                                    d.ForwardedTo == f.ForwardedTo &&
                                    d.Id > f.Id &&
                                    _context.Tasks.Any(ct =>
                                        ct.Id == d.OriginalTaskId &&
                                        ct.CreatedBy == f.ForwardedTo &&
                                        ct.AssignedTo == f.ForwardedTo &&
                                        ct.Status == "Done"))),

                        forwardedIgnoredCount = _context.ForwardedTasks
                            .Count(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedBy == userId.Value &&
                                _context.ForwardedTasks.Any(d =>
                                    d.ForwardedBy == userId.Value &&
                                    d.ForwardedTo == f.ForwardedTo &&
                                    d.Id > f.Id &&
                                    _context.Tasks.Any(ct =>
                                        ct.Id == d.OriginalTaskId &&
                                        ct.CreatedBy == f.ForwardedTo &&
                                        ct.AssignedTo == f.ForwardedTo &&
                                        ct.Status == "Ignored")))
                    })
                    .ToListAsync();

                // Task 4: additive blocked-state fields per task
                // (isBlocked, blockedReason, incompleteDependencies…),
                // computed in one batched closure load.
                var dependencyInfos = await _dependencies.GetInfosAsync(tasks.Select(t => t.id).ToList());
                var enrichedTasks = TaskDependencyService.Enrich(tasks, t => t.id, dependencyInfos);

                return Ok(new
                {
                    success = true,
                    message = "Personal dashboard tasks fetched successfully.",
                    count = tasks.Count,
                    data = enrichedTasks
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch personal dashboard tasks.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpGet("task/{id}")]
        public async Task<IActionResult> GetTaskById(int id)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var task = await _context.Tasks
                    .AsNoTracking()
                    .Where(t => t.Id == id)
                    .Select(t => new
                    {
                        t.Id,
                        t.Title,
                        t.Description,
                        t.IsTimeBased,
                        t.DueDate,
                        t.DueTime,
                        t.GroupId,

                        GroupName =
                            t.Group != null
                                ? t.Group.Name
                                : null,

                        t.CreatedBy,

                        CreatedByName =
                            ((t.CreatedByNavigation.FirstName ?? "") + " " +
                             (t.CreatedByNavigation.LastName ?? "")).Trim(),

                        t.AssignedTo,

                        AssignedToName =
                            t.AssignedToNavigation != null
                                ? ((t.AssignedToNavigation.FirstName ?? "") + " " +
                                   (t.AssignedToNavigation.LastName ?? "")).Trim()
                                : null,

                        t.Status,

                        // Task priority (Low / Medium / High) — shown in the
                        // task detail screen and used by the Edit screens as
                        // the initial value of the priority selector.
                        t.Priority,

                        // Custom Task Privacy & Visibility Management —
                        // Everyone / MyGroups / Selected. See
                        // Services/TaskVisibilityAccess.cs.
                        t.Visibility,

                        t.Latitude,
                        t.Longitude,
                        t.GeofenceRadiusMeters,
                        t.GeofenceEnabled,
                        t.IsGroupArrival,
                        t.GroupArrivalStatus,
                        t.DestinationName,
                        t.DestinationAddress,
                        t.ArrivalNotified,
                        t.CreatedAt,
                        t.UpdatedAt,

                        // -------- recurring task (null for a one-off task) --------
                        t.RecurrenceSeriesId,
                        t.OccurrenceDate,

                        RecurrenceType = t.RecurrenceSeries != null
                            ? t.RecurrenceSeries.RecurrenceType
                            : null,
                        RecurrenceDaysOfWeek = t.RecurrenceSeries != null
                            ? t.RecurrenceSeries.DaysOfWeek
                            : null,
                        RecurrenceDayOfMonth = t.RecurrenceSeries != null
                            ? t.RecurrenceSeries.DayOfMonth
                            : null,
                        RecurrenceIsActive = t.RecurrenceSeries != null
                            ? t.RecurrenceSeries.IsActive
                            : (bool?)null,
                        RecurrenceStartDate = t.RecurrenceSeries != null
                            ? t.RecurrenceSeries.StartDate
                            : (DateOnly?)null,
                        RecurrenceNextDate = t.RecurrenceSeries != null
                            ? t.RecurrenceSeries.NextOccurrenceDate
                            : (DateOnly?)null,
                        RecurrenceCreatedBy = t.RecurrenceSeries != null
                            ? t.RecurrenceSeries.CreatedBy
                            : (int?)null
                    })
                    .FirstOrDefaultAsync();

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool allowed =
                    task.CreatedBy == userId.Value ||
                    task.AssignedTo == userId.Value ||
                    (
                        task.GroupId != null &&
                        await _context.GroupMembers.AnyAsync(m =>
                            m.GroupId == task.GroupId &&
                            m.UserId == userId.Value)
                    ) ||
                    // Custom Task Privacy & Visibility Management: a pure
                    // widening on top of every check above — never a
                    // replacement for them. See TaskVisibilityAccess.
                    await _taskVisibility.CanViewTaskAsync(
                        task.Id, task.CreatedBy, task.GroupId, task.Visibility,
                        userId.Value, HttpContext.RequestAborted);

                if (!allowed)
                {
                    return Forbid();
                }

                var mentions = await (
                    from mention in _context.TaskMentions.AsNoTracking()
                    join member in _context.Users.AsNoTracking()
                        on mention.MentionedUserId equals member.Id
                    where mention.TaskId == task.Id
                    select new
                    {
                        mentionedUserId = mention.MentionedUserId,
                        mentionedUserName = ((member.FirstName ?? "") + " " + (member.LastName ?? "")).Trim()
                    }
                ).ToListAsync();

                // Custom Task Privacy & Visibility Management — only loaded
                // for Selected mode, since it's the only mode with a
                // concrete audience list to show.
                var visibilityUsers = string.Equals(
                    task.Visibility, TaskVisibilityOptions.Selected, StringComparison.OrdinalIgnoreCase)
                    ? await (
                        from v in _context.TaskVisibilityUsers.AsNoTracking()
                        join member in _context.Users.AsNoTracking()
                            on v.SelectedUserId equals member.Id
                        where v.TaskId == task.Id
                        select new
                        {
                            userId = v.SelectedUserId,
                            userName = ((member.FirstName ?? "") + " " + (member.LastName ?? "")).Trim()
                        }
                    ).ToListAsync()
                    : new();

                var requiredMemberCount = task.IsGroupArrival
                    ? await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id)
                    : 0;
                var arrivedMemberCount = task.IsGroupArrival
                    ? await _context.TaskRequiredMembers.CountAsync(m => m.TaskId == task.Id && m.HasArrived)
                    : 0;

                bool isTimeBased =
                    task.IsTimeBased &&
                    task.DueTime.HasValue;

                bool hasPlace =
                    task.Latitude != null &&
                    task.Longitude != null;

                // Task 4: dependency state for the detail screen.
                // (Stub entity: the service only reads these fields,
                // and `task` here is the anonymous projection above.)
                var dependencyTaskStub = new Models.Task
                {
                    Id = task.Id,
                    Title = task.Title,
                    Status = task.Status,
                    GroupId = task.GroupId,
                    CreatedBy = task.CreatedBy,
                    AssignedTo = task.AssignedTo
                };
                var depInfo = await _dependencies.GetInfoAsync(task.Id, true, HttpContext.RequestAborted);
                var canManageDependencies = await _dependencies.CanManageDependenciesAsync(
                    dependencyTaskStub, userId.Value, HttpContext.RequestAborted);

                return Ok(new
                {
                    success = true,
                    message = "Task fetched successfully.",
                    data = new
                    {
                        id = task.Id,
                        title = task.Title,
                        description = task.Description,

                        isTimeBased = isTimeBased,
                        isLocationBased = hasPlace,

                        isCompleted =
                            string.Equals(
                                task.Status,
                                "Done",
                                StringComparison.OrdinalIgnoreCase),

                        status = task.Status,

                        // Task 4: calculated dependency state. `status`
                        // above stays the stored status; blocked is
                        // effective-only and never overwrites it.
                        isBlocked = depInfo.IsBlocked,
                        blockedReason = depInfo.BlockedReason,
                        dependencyCount = depInfo.DependencyCount,
                        completedDependencyCount = depInfo.CompletedDependencyCount,
                        effectiveCompletedDependencyCount = depInfo.EffectiveCompletedDependencyCount,
                        isEffectivelyCompleted = depInfo.IsEffectivelyCompleted,
                        dependencies = depInfo.Dependencies,
                        incompleteDependencies = depInfo.IncompleteDependencies,
                        dependentTasks = depInfo.DependentTasks,
                        canManageDependencies = canManageDependencies,

                        dueDate = task.DueDate,
                        dueTime = task.DueTime,

                        groupId = task.GroupId,
                        groupName = task.GroupName,

                        createdBy = task.CreatedBy,
                        createdByName = task.CreatedByName,

                        assignedTo = task.AssignedTo,
                        assignedToName = task.AssignedToName,
                        mentions,

                        visibility = task.Visibility,
                        visibilityUsers = visibilityUsers,

                        latitude = task.Latitude,
                        longitude = task.Longitude,
                        geofenceRadiusMeters = task.GeofenceRadiusMeters,
                        geofenceEnabled = task.GeofenceEnabled,
                        isGroupArrival = task.IsGroupArrival,
                        groupArrivalStatus = task.GroupArrivalStatus,
                        destinationName = task.DestinationName,
                        destinationAddress = task.DestinationAddress,
                        arrivalNotified = task.ArrivalNotified,
                        requiredMemberCount,
                        arrivedMemberCount,

                        // -------- recurrence --------
                        // Shown on the task details screen ("Repeats every
                        // Monday") and used to decide whether the edit /
                        // stop / resume actions are offered.
                        recurrenceSeriesId = task.RecurrenceSeriesId,
                        occurrenceDate = task.OccurrenceDate,
                        isRecurring = task.RecurrenceSeriesId != null,
                        recurrence = task.RecurrenceSeriesId == null ? null : new
                        {
                            seriesId = task.RecurrenceSeriesId,
                            recurrenceType = task.RecurrenceType,
                            daysOfWeek = TaskRecurrenceService.ParseDays(task.RecurrenceDaysOfWeek),
                            dayOfMonth = task.RecurrenceDayOfMonth,
                            isActive = task.RecurrenceIsActive ?? false,
                            startDate = task.RecurrenceStartDate,
                            nextOccurrenceDate = task.RecurrenceNextDate,
                            createdBy = task.RecurrenceCreatedBy,
                            description = TaskRecurrenceService.Describe(
                                task.RecurrenceType, task.RecurrenceDaysOfWeek, task.RecurrenceDayOfMonth)
                        },

                        isForwarded = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == task.Id &&
                            f.ForwardedTo == userId.Value),

                        forwardedByUserId = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == task.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (int?)f.ForwardedBy)
                            .FirstOrDefault(),

                        forwardedByName = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == task.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
                            .FirstOrDefault(),

                        forwardedAt = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == task.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (DateTime?)f.ForwardedAt)
                            .FirstOrDefault(),

                        createdAt = task.CreatedAt,
                        updatedAt = task.UpdatedAt
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetTaskById Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch task."
                });
            }
        }

        // ============================================================
        // PUT: api/Task/task/{id}/priority
        // ------------------------------------------------------------
        // Changes ONLY the priority of a task (any type: time based,
        // non-time based, location based — personal or group).
        //
        // Why a dedicated endpoint instead of the full edit screens?
        // The three Edit screens (time / non-time / location) are
        // separate implementations, so putting priority inside them
        // would mean repeating the same wiring three times. One small
        // endpoint + one control on the task detail screen covers every
        // task type and keeps the existing edit flows untouched.
        //
        // Creator only — the same rule as PUT api/Managment/{id}.
        // ============================================================
        [HttpPut("task/{id:int}/priority")]
        public async Task<IActionResult> UpdateTaskPriority(
            int id,
            [FromBody] UpdateTaskPriorityRequest request)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                if (request == null || string.IsNullOrWhiteSpace(request.Priority))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Priority is required."
                    });
                }

                if (!TaskPriorityOptions.TryNormalize(request.Priority, out var priority))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Priority must be Low, Medium or High."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                if (task.CreatedBy != userId.Value)
                {
                    return StatusCode(403, new
                    {
                        success = false,
                        message = "Only the task creator can change its priority."
                    });
                }

                task.Priority = priority;
                task.UpdatedAt = AppClock.Now;

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Task priority updated.",
                    data = new
                    {
                        id = task.Id,
                        priority = task.Priority,
                        priorityWeight = TaskPriorityOptions.Weight(task.Priority)
                    }
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to update the task priority.",
                    error = "An internal server error occurred."
                });
            }
        }

        // ============================================================
        // PUT: api/Task/task/{id}/visibility
        // ------------------------------------------------------------
        // Custom Task Privacy & Visibility Management. Changes ONLY the
        // Visibility of a task (any type, personal or group) — mirrors
        // UpdateTaskPriority above: a dedicated small endpoint instead
        // of touching the general PUT api/Managment/{id} edit endpoint
        // (which stays creator-only and untouched) or the three
        // separate Edit screens.
        //
        // Authorization: the task's creator, OR — for a group task —
        // that group's creator (GroupsUsers.CreatedBy). This is
        // intentionally wider than Priority's creator-only rule, per
        // the feature's own "owner or administrator" requirement.
        //
        // Selected-people ids are validated against the TASK OWNER's
        // contact directory (never the caller's), via the same
        // TaskRecipientDirectory already used for forwarding/
        // assignment — so a group admin editing someone else's task
        // can still only grant access to people the owner actually
        // knows.
        // ============================================================
        [HttpPut("task/{id:int}/visibility")]
        public async Task<IActionResult> UpdateTaskVisibility(
            int id,
            [FromBody] UpdateTaskVisibilityRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                if (!TaskVisibilityOptions.TryNormalize(request?.Visibility, out var visibility))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Visibility must be Everyone, MyGroups or Selected."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool isOwner = task.CreatedBy == userId.Value;
                bool isGroupAdmin = false;

                if (!isOwner && task.GroupId != null)
                {
                    isGroupAdmin = await _context.GroupsUsers
                        .AnyAsync(g => g.Id == task.GroupId.Value && g.CreatedBy == userId.Value, cancellationToken);
                }

                if (!isOwner && !isGroupAdmin)
                {
                    return StatusCode(403, new
                    {
                        success = false,
                        message = "Only the task owner or the group's creator can change its visibility."
                    });
                }

                var requestedIds = new List<int>();

                if (visibility == TaskVisibilityOptions.Selected)
                {
                    requestedIds = (request?.SelectedUserIds ?? new List<int>())
                        .Where(uid => uid > 0 && uid != task.CreatedBy)
                        .Distinct()
                        .ToList();

                    if (requestedIds.Count > 0)
                    {
                        // Validated against the OWNER's directory, not the
                        // caller's — the owner is whose contacts these are.
                        var ownerDirectory = await TaskRecipientDirectory.LoadAsync(
                            _context, task.CreatedBy, cancellationToken);
                        var allowedIds = ownerDirectory.Contacts
                            .Select(c => c.UserId)
                            .ToHashSet();

                        if (requestedIds.Any(uid => !allowedIds.Contains(uid)))
                        {
                            return StatusCode(403, new
                            {
                                success = false,
                                message = "Selected people must be an active registered contact of the task owner."
                            });
                        }
                    }
                }

                var existingIds = await _taskVisibility.GetAudienceAsync(task.Id, cancellationToken);
                var requestedSet = requestedIds.ToHashSet();

                // Switching away from Selected clears the whole audience
                // (requestedSet is empty in that case), so nothing stale can
                // reactivate silently if the owner switches back later.
                var toRemove = existingIds.Where(uid => !requestedSet.Contains(uid)).ToList();
                var toAdd = requestedSet.Where(uid => !existingIds.Contains(uid)).ToList();

                if (toRemove.Count > 0)
                {
                    var rowsToRemove = await _context.TaskVisibilityUsers
                        .Where(v => v.TaskId == task.Id && toRemove.Contains(v.SelectedUserId))
                        .ToListAsync(cancellationToken);

                    _context.TaskVisibilityUsers.RemoveRange(rowsToRemove);
                }

                var nowPkt = AppClock.Now;

                if (toAdd.Count > 0)
                {
                    _context.TaskVisibilityUsers.AddRange(toAdd.Select(uid => new TaskVisibilityUser
                    {
                        TaskId = task.Id,
                        SelectedUserId = uid,
                        AddedAt = nowPkt
                    }));
                }

                task.Visibility = visibility;
                task.UpdatedAt = nowPkt;

                // Notify only newly-added people, only in Selected mode — no
                // notice for Everyone/MyGroups (no bounded audience to tell)
                // and none for removed people (silent revocation).
                if (visibility == TaskVisibilityOptions.Selected && toAdd.Count > 0)
                {
                    var caller = await _context.Users.AsNoTracking()
                        .FirstOrDefaultAsync(u => u.Id == userId.Value, cancellationToken);
                    var callerName = caller == null
                        ? "Someone"
                        : $"{caller.FirstName} {caller.LastName}".Trim();

                    foreach (var addedUserId in toAdd)
                    {
                        _context.Notifications.Add(new Notification
                        {
                            TaskId = task.Id,
                            UserId = addedUserId,
                            SenderId = userId.Value,
                            Type = "TaskVisibilityShared",
                            Message = $"{callerName} shared the task \"{task.Title}\" with you.",
                            IsRead = false,
                            SentAt = nowPkt
                        });
                    }
                }

                await _context.SaveChangesAsync(cancellationToken);

                return Ok(new
                {
                    success = true,
                    message = "Task visibility updated.",
                    data = new
                    {
                        id = task.Id,
                        visibility = task.Visibility,
                        selectedUserIds = visibility == TaskVisibilityOptions.Selected
                            ? requestedIds
                            : new List<int>()
                    }
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to update the task visibility.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpDelete("task/{id}")]
        public async Task<IActionResult> DeleteTask(int id)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                // Creator-only delete: the task's creator may delete it;
                // group members — including the assigned member — may not.
                // (Previously the assigned member could also delete, which
                // let a member remove someone else's task.)
                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t =>
                        t.Id == id &&
                        t.CreatedBy == userId.Value);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                // Task 4: refuse to delete a task that participates in
                // any dependency (as dependent or as prerequisite).
                // Removing the links first (Task Dependencies section
                // on the task screen) is the explicit cleanup path;
                // the DependsOnTaskId RESTRICT foreign key is the
                // database-level backstop.
                var dependencyLinkCount = await _context.TaskDependencies.CountAsync(d =>
                    d.TaskId == task.Id || d.DependsOnTaskId == task.Id);
                if (dependencyLinkCount > 0)
                {
                    return Conflict(new
                    {
                        success = false,
                        message = "This task has task dependencies. Remove its dependencies first, then delete it."
                    });
                }

                // Attachment rows are removed by the TaskAttachments -> Tasks
                // foreign key cascade. Collect the files BEFORE the delete so
                // they can be removed from disk afterwards.
                var attachmentPaths = await _context.TaskAttachments
                    .Where(a => a.TaskId == task.Id)
                    .Select(a => a.FilePath)
                    .ToListAsync();

                _context.Tasks.Remove(task);

                await _context.SaveChangesAsync();

                foreach (var path in attachmentPaths)
                {
                    _attachmentStorage.Delete(path);
                }

                return Ok(new
                {
                    success = true,
                    message = "Task deleted successfully.",
                    taskId = id
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpDelete("group/{id}")]
        public async Task<IActionResult> DeleteGroup(int id)
        {
            try
            {

                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var group = await _context.GroupsUsers
                    .Include(g => g.Tasks)
                    .Include(g => g.GroupMembers)
                    .FirstOrDefaultAsync(g => g.Id == id);

                if (group == null)
                {
                    return NotFound(new { success = false, message = "Group not found." });
                }

                if (group.CreatedBy != userId.Value)
                {
                    return Forbid();
                }

                // Attachment files belonging to the group's tasks. Collected
                // BEFORE the delete: the rows are removed by the
                // TaskAttachments -> Tasks foreign key cascade, the files on
                // disk have to be removed explicitly afterwards. The whole
                // delete stays one SaveChanges, exactly as before.
                var attachmentPaths = new List<string>();

                if (group.Tasks != null && group.Tasks.Any())
                {
                    var groupTaskIds = group.Tasks.Select(t => t.Id).ToList();

                    attachmentPaths = await _context.TaskAttachments
                        .Where(a => groupTaskIds.Contains(a.TaskId))
                        .Select(a => a.FilePath)
                        .ToListAsync();

                    // Task 4: dependency links between this group's own
                    // tasks are deleted with the group (cross-group
                    // links cannot exist, so nothing outside is touched).
                    var internalDependencies = await _context.TaskDependencies
                        .Where(d => groupTaskIds.Contains(d.TaskId))
                        .ToListAsync();
                    _context.TaskDependencies.RemoveRange(internalDependencies);

                    _context.Tasks.RemoveRange(group.Tasks);
                }

                if (group.GroupMembers != null && group.GroupMembers.Any())
                {
                    _context.GroupMembers.RemoveRange(group.GroupMembers);
                }

                _context.GroupsUsers.Remove(group);
                await _context.SaveChangesAsync();

                foreach (var path in attachmentPaths)
                {
                    _attachmentStorage.Delete(path);
                }

                return Ok(new { success = true, message = "Group deleted successfully.", groupId = id });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "Failed to delete group." });
            }
        }

        [HttpPost("{id}/snooze")]
        public async Task<IActionResult> SnoozeTask(
            int id,
            [FromBody] SnoozeTaskRequest request)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                if (request == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                if (request.MinutesToSnooze < 1 ||
                    request.MinutesToSnooze > 1440)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "MinutesToSnooze must be between 1 and 1440."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(x =>
                        x.Id == id &&
                        (
                            x.AssignedTo == userId.Value ||
                            (
                                x.AssignedTo == null &&
                                x.CreatedBy == userId.Value
                            )
                        ));

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                if (task.Status == "Done")
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Completed task cannot be snoozed."
                    });
                }

                if (task.DueDate == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Task has no due date."
                    });
                }

                DateTime wakeTime =
                    AppClock.Now.AddMinutes(request.MinutesToSnooze);

                var snoozeLog = new SnoozeLog
                {
                    TaskId = task.Id,
                    UserId = userId.Value,
                    SnoozedAt = AppClock.Now,
                    WakeAt = wakeTime
                };

                _context.SnoozeLogs.Add(snoozeLog);

                task.UpdatedAt = AppClock.Now;

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message =
                        $"Task snoozed for {request.MinutesToSnooze} minutes.",
                    taskId = task.Id,
                    wakeAt = wakeTime,
                    dueDate = task.DueDate,
                    dueTime = task.DueTime,
                    status = task.Status
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("clashes")]
        public async Task<IActionResult> GetClashes()
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var tasks = await _context.Tasks
                    .AsNoTracking()
                    .Include(t => t.Group)
                    .Where(t =>
                        (
                            t.AssignedTo == userId.Value ||
                            (
                                t.AssignedTo == null &&
                                t.CreatedBy == userId.Value
                            )
                        ) &&
                        t.Status != "Done" &&
                        t.Status != "Cancelled" &&
                        t.DueDate != null &&
                        t.DueTime != null &&
                        t.IsTimeBased)
                    .OrderBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime)
                    .ToListAsync();

                var clashGroups = tasks
                    .GroupBy(t => new
                    {
                        t.DueDate,
                        t.DueTime
                    })
                    .Where(g => g.Count() > 1)
                    .ToList();

                var result = clashGroups.Select(g => new
                {
                    dueDate = g.Key.DueDate,
                    dueTime = g.Key.DueTime,

                    tasks = g.Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        groupName =
                            t.Group != null
                                ? t.Group.Name
                                : null
                    })
                });

                return Ok(new
                {
                    success = true,
                    data = result
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("geofences")]
        public async Task<IActionResult> GetGeofences()
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var geofences = await _context.Tasks
                    .AsNoTracking()
                    .Include(t => t.Group)
                    .Where(t =>
                        (
                            t.AssignedTo == userId.Value ||
                            (
                                t.AssignedTo == null &&
                                t.CreatedBy == userId.Value
                            )
                        ) &&
                        t.Status != "Done" &&
                        t.Status != "Cancelled" &&
                        t.Status != "Expired" &&
                        !t.IsGroupArrival &&
                        t.GeofenceEnabled &&
                        t.Latitude != null &&
                        t.Longitude != null)
                    .OrderBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,

                        title = t.Title,

                        description = t.Description,

                        latitude = t.Latitude,

                        longitude = t.Longitude,

                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

                        status = t.Status,

                        dueDate = t.DueDate,

                        dueTime = t.DueTime,

                        isTimeBased = t.IsTimeBased,

                        groupName =
                            t.Group != null
                                ? t.Group.Name
                                : null
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,

                    message = "Geofence targets loaded successfully.",

                    count = geofences.Count,

                    data = geofences
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetGeofences Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to load geofence targets."
                });
            }
        }

        [HttpGet("history")]
        public async Task<IActionResult> GetTaskHistory(
         [FromQuery] bool isTimeBased,
         [FromQuery] bool? locationBased)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var memberGroupIds = _context.GroupMembers
                    .Where(gm => gm.UserId == userId.Value)
                    .Select(gm => (int?)gm.GroupId);

                var createdGroupIds = _context.GroupsUsers
                    .Where(g => g.CreatedBy == userId.Value)
                    .Select(g => (int?)g.Id);

                var baseQuery = _context.Tasks
                    .AsNoTracking()
                    .Where(t =>
                        t.AssignedTo == userId.Value ||
                        (
                            t.AssignedTo == null &&
                            t.CreatedBy == userId.Value
                        ) ||
                        (
                            t.GroupId != null &&
                            (memberGroupIds.Contains(t.GroupId) ||
                             createdGroupIds.Contains(t.GroupId))
                        ));

                if (isTimeBased)
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == true);
                }
                else if (locationBased == true)
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == false &&
                        t.Latitude != null &&
                        t.Longitude != null);
                }
                else if (locationBased == false)
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == false &&
                        t.Latitude == null &&
                        t.Longitude == null);
                }
                else
                {

                    baseQuery = baseQuery.Where(t =>
                        t.IsTimeBased == false);
                }

                var doneTasks = await baseQuery
                    .Where(t =>
                        t.Status == "Done")
                    .OrderByDescending(t => t.DueDate)
                    .ThenByDescending(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        isTimeBased = t.IsTimeBased,
                        status = t.Status,
                        isCompleted = true,
                        groupId = t.GroupId,

                        // Task priority (additive) — the history list shows
                        // the same badge as the dashboards.
                        priority = t.Priority,

                        isLocationBased =
                            t.Latitude != null &&
                            t.Longitude != null,

                        latitude = t.Latitude,
                        longitude = t.Longitude,
                        geofenceRadiusMeters = t.GeofenceRadiusMeters,
                        geofenceEnabled = t.GeofenceEnabled,

                        // -------- recurring task flags (additive) --------
                        recurrenceSeriesId = t.RecurrenceSeriesId,
                        occurrenceDate = t.OccurrenceDate,
                        isRecurring = t.RecurrenceSeriesId != null,

                        isForwarded = _context.ForwardedTasks.Any(f =>
                            f.OriginalTaskId == t.Id &&
                            f.ForwardedTo == userId.Value),

                        forwardedByName = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
                            .FirstOrDefault(),

                        forwardedAt = _context.ForwardedTasks
                            .Where(f =>
                                f.OriginalTaskId == t.Id &&
                                f.ForwardedTo == userId.Value)
                            .OrderByDescending(f => f.ForwardedAt)
                            .Select(f => (DateTime?)f.ForwardedAt)
                            .FirstOrDefault()
                    })
                    .ToListAsync();

                var expiredTasks = await baseQuery
                    .Where(t =>
                        t.Status == "Expired")
                    .OrderByDescending(t => t.DueDate)
                    .ThenByDescending(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        isTimeBased = t.IsTimeBased,
                        status = t.Status,
                        isCompleted = false,
                        isExpired = true,
                        expiredAt = t.UpdatedAt,
                        groupId = t.GroupId,

                        // Task priority (additive) — the history list shows
                        // the same badge as the dashboards.
                        priority = t.Priority,

                        isLocationBased =
                            t.Latitude != null &&
                            t.Longitude != null,

                        latitude = t.Latitude,
                        longitude = t.Longitude,
                        geofenceRadiusMeters = t.GeofenceRadiusMeters,
                        geofenceEnabled = t.GeofenceEnabled,

                        recurrenceSeriesId = t.RecurrenceSeriesId,
                        occurrenceDate = t.OccurrenceDate,
                        isRecurring = t.RecurrenceSeriesId != null
                    })
                    .ToListAsync();

                // Ignored tasks (explicit Ignore button — personal/forwarded
                // tasks only) were never surfaced anywhere in the app's
                // history views before. Same shape/query pattern as
                // done/expired above, purely additive.
                var ignoredTasks = await baseQuery
                    .Where(t =>
                        t.Status == "Ignored")
                    .OrderByDescending(t => t.UpdatedAt)
                    .Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        isTimeBased = t.IsTimeBased,
                        status = t.Status,
                        isIgnored = true,
                        ignoredAt = t.UpdatedAt,
                        groupId = t.GroupId,

                        priority = t.Priority,

                        isLocationBased =
                            t.Latitude != null &&
                            t.Longitude != null,

                        latitude = t.Latitude,
                        longitude = t.Longitude,
                        geofenceRadiusMeters = t.GeofenceRadiusMeters,
                        geofenceEnabled = t.GeofenceEnabled,

                        recurrenceSeriesId = t.RecurrenceSeriesId,
                        occurrenceDate = t.OccurrenceDate,
                        isRecurring = t.RecurrenceSeriesId != null
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    message = "Completed task history fetched successfully.",

                    data = new
                    {
                        pending = Array.Empty<object>(),
                        done = doneTasks,
                        expired = expiredTasks,
                        ignored = ignoredTasks,
                        upcoming = Array.Empty<object>()
                    },

                    counts = new
                    {
                        pending = 0,
                        done = doneTasks.Count,
                        expired = expiredTasks.Count,
                        ignored = ignoredTasks.Count,
                        upcoming = 0
                    }
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch task history.",
                    error = "An internal server error occurred."
                });
            }
        }

        // ============================================================
        // GET api/Task/overview
        // ------------------------------------------------------------
        // Every real task this user is involved with, in any way, status-
        // counted — personal tasks they created, tasks directly assigned
        // to them, AND every task in a group they belong to/created
        // (whole-group "pick" tasks, arrival tasks, etc.). Unlike the
        // Reliability feature (TaskReliabilityController), this does NOT
        // filter by who assigned it — it is a plain activity summary, the
        // same "everything I can see" visibility rule GetTaskHistory
        // already uses for its base query, just without the time/location
        // split and without the "someone else assigned it" restriction.
        // ============================================================
        [HttpGet("overview")]
        public async Task<IActionResult> GetTaskOverview()
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var memberGroupIds = _context.GroupMembers
                    .Where(gm => gm.UserId == userId.Value)
                    .Select(gm => (int?)gm.GroupId);

                var createdGroupIds = _context.GroupsUsers
                    .Where(g => g.CreatedBy == userId.Value)
                    .Select(g => (int?)g.Id);

                var visibleStatuses = await _context.Tasks
                    .AsNoTracking()
                    .Where(t =>
                        t.CreatedBy == userId.Value ||
                        t.AssignedTo == userId.Value ||
                        (
                            t.GroupId != null &&
                            (memberGroupIds.Contains(t.GroupId) ||
                             createdGroupIds.Contains(t.GroupId))
                        ))
                    .Select(t => t.Status)
                    .ToListAsync();

                int done = 0, expired = 0, ignored = 0, pending = 0, cancelled = 0, other = 0;

                foreach (var raw in visibleStatuses)
                {
                    var status = (raw ?? "").Trim();

                    if (string.Equals(status, "Done", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
                        done++;
                    else if (string.Equals(status, "Expired", StringComparison.OrdinalIgnoreCase))
                        expired++;
                    else if (string.Equals(status, "Ignored", StringComparison.OrdinalIgnoreCase))
                        ignored++;
                    else if (string.Equals(status, "Cancelled", StringComparison.OrdinalIgnoreCase))
                        cancelled++;
                    else if (string.Equals(status, "Pending", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(status, "Snoozed", StringComparison.OrdinalIgnoreCase))
                        pending++;
                    else
                        other++;
                }

                return Ok(new
                {
                    success = true,
                    message = "Task overview computed.",
                    data = new
                    {
                        totalTasks = visibleStatuses.Count,
                        done,
                        expired,
                        ignored,
                        pending,
                        cancelled,
                        other
                    }
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch task overview.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("{id}/pick")]
        public async Task<IActionResult> PickTask(int id)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (string.IsNullOrEmpty(userIdClaim))
                    return Unauthorized(new { message = "User not authenticated." });

                if (!int.TryParse(userIdClaim, out int userId))
                    return Unauthorized(new { message = "Invalid user ID." });

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id);

                if (task == null)
                    return NotFound(new { message = "Task not found." });

                if (!task.GroupId.HasValue)
                    return BadRequest(new { message = "This is not a group task." });

                if (task.IsGroupArrival)
                    return BadRequest(new { message = "Arrival tasks cannot be picked by one member. Use the group arrival screen to check in." });

                if (task.Status != "Pending")
                    return BadRequest(new
                    {
                        message = "This task is no longer available."
                    });

                // Feature 8 (spec §12.16): while a nearest-member assignment
                // process is active, picking would bypass the sequential
                // offer queue. The task goes to whoever ACCEPTS the offer.
                bool assignmentInProgress = await _context.TaskAssignmentProcesses
                    .AnyAsync(p => p.TaskId == task.Id && p.ProcessStatus == "Pending");
                if (assignmentInProgress)
                    return Conflict(new
                    {
                        message = "Nearest-member assignment is in progress for this task. Wait for its outcome, or ask the task creator to cancel it."
                    });

                var member = await _context.GroupMembers
                    .FirstOrDefaultAsync(m =>
                        m.GroupId == task.GroupId.Value &&
                        m.UserId == userId);

                if (member == null)
                    return Forbid();

                var user = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == userId);

                if (user == null)
                    return Unauthorized();

                task.AssignedTo = userId;

                // VIP auto-priority: if the creator has this picker marked as
                // one of their own VIP persons, the task becomes High priority
                // now that they're the one responsible for it (same rule as
                // CreateTask/ForwardTask — see Services/VipPersonMatcher.cs).
                if (await VipPersonMatcher.IsVipAsync(_context, task.CreatedBy, userId))
                {
                    task.Priority = TaskPriorityOptions.High;
                }

                var userName = $"{user.FirstName} {user.LastName}".Trim();

                var groupMemberUserIds = await _context.GroupMembers
                    .Where(m =>
                        m.GroupId == task.GroupId.Value &&
                        m.UserId != null &&
                        m.UserId != userId)
                    .Select(m => m.UserId!.Value)
                    .Distinct()
                    .ToListAsync();

                foreach (var receiverId in groupMemberUserIds)
                {
                    _context.Notifications.Add(new Notification
                    {
                        TaskId = task.Id,
                        UserId = receiverId,
                        SenderId = userId,
                        Type = "TaskPicked",
                        Message = $"{userName} picked the task \"{task.Title}\".",
                        IsRead = false,
                        SentAt = AppClock.Now
                    });
                }

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Task picked successfully.",
                    taskId = task.Id,
                    assignedTo = userId,
                    assignedToName = userName
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    message = "Error while picking task.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("{id}/ignore")]
        public async Task<IActionResult> IgnoreTask(int id)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (string.IsNullOrEmpty(userIdClaim))
                    return Unauthorized(new { message = "User not authenticated." });

                if (!int.TryParse(userIdClaim, out int userId))
                    return Unauthorized(new { message = "Invalid user ID." });

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == id);

                if (task == null)
                    return NotFound(new { message = "Task not found." });

                if (!task.GroupId.HasValue)
                {
                    if (task.AssignedTo != userId &&
                        task.CreatedBy != userId)
                    {
                        return Forbid();
                    }
                }
                else
                {
                    var member = await _context.GroupMembers
                        .FirstOrDefaultAsync(m =>
                            m.GroupId == task.GroupId.Value &&
                            m.UserId == userId);

                    if (member == null)
                        return Forbid();
                }

                var user = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == userId);

                if (user == null)
                    return Unauthorized();

                var userName = $"{user.FirstName} {user.LastName}".Trim();

                var receiverIds = new List<int>();
                int? originalTaskIdForForwarder = null;
                int? forwarderId = null;

                if (task.GroupId.HasValue)
                {

                    receiverIds = await _context.GroupMembers
                        .Where(m =>
                            m.GroupId == task.GroupId.Value &&
                            m.UserId != null &&
                            m.UserId != userId)
                        .Select(m => m.UserId!.Value)
                        .Distinct()
                        .ToListAsync();
                }
                else
                {

                    var forwardedDelivery = await _context.ForwardedTasks
                        .Where(f =>
                            f.OriginalTaskId == task.Id &&
                            f.ForwardedTo == userId)
                        .OrderByDescending(f => f.ForwardedAt)
                        .FirstOrDefaultAsync();

                    if (forwardedDelivery != null)
                    {
                        forwarderId = forwardedDelivery.ForwardedBy;

                        originalTaskIdForForwarder = await _context.ForwardedTasks
                            .Where(f =>
                                f.ForwardedBy == forwardedDelivery.ForwardedBy &&
                                f.ForwardedTo == forwardedDelivery.ForwardedTo &&
                                f.Id < forwardedDelivery.Id &&
                                f.OriginalTaskId != task.Id)
                            .OrderByDescending(f => f.Id)
                            .Select(f => (int?)f.OriginalTaskId)
                            .FirstOrDefaultAsync();

                        if (forwardedDelivery.ForwardedBy != userId)
                        {
                            receiverIds.Add(forwardedDelivery.ForwardedBy);
                        }
                    }
                }

                foreach (var receiverId in receiverIds)
                {
                    bool receiverIsForwarder =
                        forwarderId.HasValue &&
                        receiverId == forwarderId.Value &&
                        receiverId != userId;

                    _context.Notifications.Add(new Notification
                    {
                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
                            ? originalTaskIdForForwarder.Value
                            : task.Id,
                        UserId = receiverId,
                        SenderId = userId,
                        Type = "TaskIgnored",
                        Message = $"{userName} ignored the task \"{task.Title}\".",
                        IsRead = false,
                        SentAt = AppClock.Now
                    });
                }

                if (!task.GroupId.HasValue)
                {
                    task.Status = "Ignored";
                    task.UpdatedAt = AppClock.Now;
                }

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Task ignored successfully.",
                    taskId = task.Id,
                    ignoredBy = userId,
                    ignoredByName = userName
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    message = "Error while ignoring task.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("{taskId}/mention")]
        public async Task<IActionResult> MentionUsers(int taskId, [FromBody] MentionUserRequest request)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (!int.TryParse(userIdClaim, out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                if (request == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request is required."
                    });
                }

                var mentionedUserIds = (request.MentionedUserIds ?? new List<int>())
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == taskId);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                if (!task.GroupId.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Only group tasks can contain mentions."
                    });
                }

                int groupId = task.GroupId.Value;

                bool currentUserIsMember = await _context.GroupMembers
                    .AnyAsync(m =>
                        m.GroupId == groupId &&
                        m.UserId == currentUserId);

                if (!currentUserIsMember)
                {
                    return Forbid();
                }

                if (mentionedUserIds.Count == 0)
                {
                    var existingMentions = await _context.TaskMentions
                        .Where(x => x.TaskId == taskId)
                        .Include(x => x.MentionedUser)
                        .Include(x => x.MentionedByNavigation)
                        .Select(x => new
                        {
                            id = x.Id,
                            taskId = x.TaskId,
                            mentionedUserId = x.MentionedUserId,
                            mentionedUserName =
                                ((x.MentionedUser.FirstName ?? "") + " " +
                                 (x.MentionedUser.LastName ?? "")).Trim(),
                            mentionedBy = x.MentionedBy,
                            mentionedAt = x.MentionedAt
                        })
                        .OrderByDescending(x => x.mentionedAt)
                        .ToListAsync();

                    return Ok(new
                    {
                        success = true,
                        message = "No members were selected for mention.",
                        data = existingMentions
                    });
                }

                if (mentionedUserIds.Contains(currentUserId))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "You cannot mention yourself."
                    });
                }

                var validGroupMemberIds = await _context.GroupMembers
                    .Where(m =>
                        m.GroupId == groupId &&
                        m.UserId.HasValue &&
                        mentionedUserIds.Contains(m.UserId.Value))
                    .Select(m => m.UserId!.Value)
                    .Distinct()
                    .ToListAsync();

                var invalidUserIds = mentionedUserIds
                    .Except(validGroupMemberIds)
                    .ToList();

                if (invalidUserIds.Count > 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "One or more selected users are not members of this group.",
                        invalidUserIds = invalidUserIds
                    });
                }

                var alreadyMentionedUserIds = await _context.TaskMentions
                    .Where(x =>
                        x.TaskId == taskId &&
                        mentionedUserIds.Contains(x.MentionedUserId))
                    .Select(x => x.MentionedUserId)
                    .ToListAsync();

                var newMentionedUserIds = mentionedUserIds
                    .Except(alreadyMentionedUserIds)
                    .ToList();

                var sender = await _context.Users
                    .FirstOrDefaultAsync(u => u.Id == currentUserId);

                string senderName =
                    $"{sender?.FirstName ?? ""} {sender?.LastName ?? ""}".Trim();

                if (string.IsNullOrWhiteSpace(senderName))
                {
                    senderName = "A group member";
                }

                string taskTitle = task.Title ?? "a task";

                var mentionedUsers = await _context.Users
                    .Where(u => newMentionedUserIds.Contains(u.Id))
                    .ToListAsync();

                var newMentions = new List<TaskMention>();
                var newNotifications = new List<Notification>();

                foreach (var mentionedUser in mentionedUsers)
                {
                    var mention = new TaskMention
                    {
                        TaskId = taskId,
                        MentionedUserId = mentionedUser.Id,
                        MentionedBy = currentUserId,
                        MentionedAt = AppClock.Now
                    };

                    newMentions.Add(mention);

                    var notification = new Notification
                    {
                        TaskId = taskId,
                        UserId = mentionedUser.Id,
                        SenderId = currentUserId,
                        Type = "Mention",
                        Message = $"{senderName} mentioned you in task \"{taskTitle}\".",
                        IsRead = false,
                        SentAt = AppClock.Now
                    };

                    newNotifications.Add(notification);
                }

                if (newMentions.Count > 0)
                {
                    _context.TaskMentions.AddRange(newMentions);
                }

                if (newNotifications.Count > 0)
                {
                    _context.Notifications.AddRange(newNotifications);
                }

                await _context.SaveChangesAsync();

                var result = newMentions
                    .Select(mention =>
                    {
                        var user = mentionedUsers
                            .FirstOrDefault(u => u.Id == mention.MentionedUserId);

                        return new
                        {
                            id = mention.Id,
                            taskId = mention.TaskId,
                            mentionedUserId = mention.MentionedUserId,
                            mentionedUserName =
                                $"{user?.FirstName ?? ""} {user?.LastName ?? ""}".Trim(),
                            mentionedBy = mention.MentionedBy,
                            mentionedAt = mention.MentionedAt
                        };
                    })
                    .ToList();

                return Ok(new
                {
                    success = true,
                    message = newMentions.Count == 0
                        ? "All selected members were already mentioned."
                        : $"{newMentions.Count} member(s) mentioned successfully.",
                    data = result,
                    alreadyMentionedUserIds = alreadyMentionedUserIds
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        [HttpGet("{taskId}/mentions")]
        public async Task<IActionResult> GetTaskMentions(int taskId)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (!int.TryParse(userIdClaim, out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(t => t.Id == taskId);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                if (!task.GroupId.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This is not a group task."
                    });
                }

                int groupId = task.GroupId.Value;

                bool isMember = await _context.GroupMembers
                    .AnyAsync(m =>
                        m.GroupId == groupId &&
                        m.UserId == currentUserId);

                if (!isMember)
                {
                    return Forbid();
                }

                var mentions = await _context.TaskMentions
                    .Where(x => x.TaskId == taskId)
                    .Include(x => x.MentionedUser)
                    .Include(x => x.MentionedByNavigation)
                    .Select(x => new
                    {
                        id = x.Id,

                        taskId = x.TaskId,

                        mentionedUserId = x.MentionedUserId,

                        mentionedUserName =
                            ((x.MentionedUser.FirstName ?? "") + " " +
                             (x.MentionedUser.LastName ?? "")).Trim(),

                        mentionedBy = x.MentionedBy,

                        mentionedByName =
                            ((x.MentionedByNavigation.FirstName ?? "") + " " +
                             (x.MentionedByNavigation.LastName ?? "")).Trim(),

                        mentionedAt = x.MentionedAt
                    })
                    .OrderByDescending(x => x.mentionedAt)
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    count = mentions.Count,
                    data = mentions
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An internal server error occurred."
                });
            }
        }

        // ============================================================
        // TASK COMMENTS
        // ------------------------------------------------------------
        // One endpoint set serves personal AND group tasks (single
        // TaskComments table; the kind is decided by Tasks.GroupId):
        //   GET    api/Task/{taskId}/comments        list, oldest first
        //   POST   api/Task/{taskId}/comments        add a comment
        //   PUT    api/Task/comments/{commentId}     edit your own
        //   DELETE api/Task/comments/{commentId}     delete your own
        //
        // Permissions mirror TaskAttachmentAccess exactly:
        // personal tasks - creator only; group tasks - the group's
        // creator or a currently live member (a member who has left
        // loses access immediately, including to their old comments).
        // Edit/delete additionally require authorship. The user id
        // always comes from the token, never the body.
        // ============================================================

        public const int CommentMaxLength = 2000;

        public class CommentTextDto
        {
            public string? CommentText { get; set; }
        }

        private static string CommentAuthorName(User? user) =>
            user == null ? "" : ((user.FirstName ?? "") + " " + (user.LastName ?? "")).Trim();

        private static object CommentView(TaskComment comment, string? authorName, int currentUserId) => new
        {
            id = comment.Id,
            authorName = authorName ?? "",
            commentText = comment.CommentText,
            createdAt = comment.CreatedAt,
            updatedAt = comment.UpdatedAt,
            isOwnComment = comment.UserId == currentUserId
        };

        private async Task<bool> CanAccessTaskCommentsAsync(
            int? groupId, int taskCreatedBy, int userId, CancellationToken cancellationToken)
        {
            if (groupId == null)
            {
                // PERSONAL TASK - its creator and nobody else.
                return taskCreatedBy == userId;
            }

            // GROUP TASK - the GROUP's creator (GroupsUsers.CreatedBy,
            // not the task's creator) or a currently live member.
            var groupCreatedBy = await _context.GroupsUsers
                .AsNoTracking()
                .Where(g => g.Id == groupId.Value)
                .Select(g => (int?)g.CreatedBy)
                .FirstOrDefaultAsync(cancellationToken);

            if (groupCreatedBy.HasValue && groupCreatedBy.Value == userId)
            {
                return true;
            }

            var nowPkt = AppClock.Now;

            return await _context.GroupMembers
                .AsNoTracking()
                .Where(m => m.GroupId == groupId.Value && m.UserId == userId)
                .WhereLive(nowPkt)
                .AnyAsync(cancellationToken);
        }

        private string? ValidateCommentText(string? raw)
        {
            var text = raw?.Trim();
            if (string.IsNullOrEmpty(text)) return "Comment text is required.";
            if (text.Length > CommentMaxLength) return $"Comment must be {CommentMaxLength} characters or fewer.";
            return null;
        }

        [HttpGet("{taskId:int}/comments")]
        public async Task<IActionResult> GetTaskComments(int taskId, CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                if (taskId <= 0)
                {
                    return BadRequest(new { success = false, message = "TaskId is required." });
                }

                var task = await _context.Tasks
                    .AsNoTracking()
                    .Where(t => t.Id == taskId)
                    .Select(t => new { t.Id, t.GroupId, t.CreatedBy, t.Visibility })
                    .FirstOrDefaultAsync(cancellationToken);

                if (task == null)
                {
                    return NotFound(new { success = false, message = "Task not found." });
                }

                // Viewing is widened by Task.Visibility (Everyone/MyGroups/
                // Selected); adding/editing/deleting a comment is NOT — those
                // call sites below are deliberately left on the original
                // creator-or-live-group-member check only, so a visibility
                // grant can never be used to post, edit or delete comments.
                var canViewComments =
                    await CanAccessTaskCommentsAsync(task.GroupId, task.CreatedBy, userId.Value, cancellationToken) ||
                    await _taskVisibility.CanViewTaskAsync(
                        task.Id, task.CreatedBy, task.GroupId, task.Visibility, userId.Value, cancellationToken);

                if (!canViewComments)
                {
                    return StatusCode(403, new { success = false, message = "You do not have permission to view comments for this task." });
                }

                var comments = await _context.TaskComments
                    .AsNoTracking()
                    .Include(c => c.User)
                    .Where(c => c.TaskId == taskId)
                    .OrderBy(c => c.CreatedAt)
                    .ThenBy(c => c.Id)
                    .ToListAsync(cancellationToken);

                return Ok(new
                {
                    success = true,
                    data = comments
                        .Select(c => CommentView(c, CommentAuthorName(c.User), userId.Value))
                        .ToList()
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "An internal server error occurred." });
            }
        }

        [HttpPost("{taskId:int}/comments")]
        public async Task<IActionResult> AddTaskComment(
            int taskId, [FromBody] CommentTextDto dto, CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                if (taskId <= 0)
                {
                    return BadRequest(new { success = false, message = "TaskId is required." });
                }

                if (ValidateCommentText(dto?.CommentText) is string validationError)
                {
                    return BadRequest(new { success = false, message = validationError });
                }

                var task = await _context.Tasks
                    .AsNoTracking()
                    .Where(t => t.Id == taskId)
                    .Select(t => new { t.Id, t.GroupId, t.CreatedBy })
                    .FirstOrDefaultAsync(cancellationToken);

                if (task == null)
                {
                    return NotFound(new { success = false, message = "Task not found." });
                }

                if (!await CanAccessTaskCommentsAsync(task.GroupId, task.CreatedBy, userId.Value, cancellationToken))
                {
                    return StatusCode(403, new { success = false, message = "You do not have permission to comment on this task." });
                }

                var comment = new TaskComment
                {
                    TaskId = taskId,
                    UserId = userId.Value,
                    CommentText = dto.CommentText!.Trim(),
                    CreatedAt = AppClock.Now,
                    UpdatedAt = null
                };

                _context.TaskComments.Add(comment);
                await _context.SaveChangesAsync(cancellationToken);

                var authorName = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId.Value)
                    .Select(u => ((u.FirstName ?? "") + " " + (u.LastName ?? "")).Trim())
                    .FirstOrDefaultAsync(cancellationToken);

                return StatusCode(201, new
                {
                    success = true,
                    message = "Comment added successfully.",
                    data = CommentView(comment, authorName, userId.Value)
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "An internal server error occurred." });
            }
        }

        [HttpPut("comments/{commentId:int}")]
        public async Task<IActionResult> UpdateTaskComment(
            int commentId, [FromBody] CommentTextDto dto, CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                if (ValidateCommentText(dto?.CommentText) is string validationError)
                {
                    return BadRequest(new { success = false, message = validationError });
                }

                var existing = await _context.TaskComments
                    .AsNoTracking()
                    .Where(c => c.Id == commentId)
                    .Select(c => new { c.Id, c.TaskId, c.UserId })
                    .FirstOrDefaultAsync(cancellationToken);

                if (existing == null)
                {
                    return NotFound(new { success = false, message = "Comment not found." });
                }

                var task = await _context.Tasks
                    .AsNoTracking()
                    .Where(t => t.Id == existing.TaskId)
                    .Select(t => new { t.Id, t.GroupId, t.CreatedBy })
                    .FirstOrDefaultAsync(cancellationToken);

                if (task == null)
                {
                    return NotFound(new { success = false, message = "Task not found." });
                }

                if (!await CanAccessTaskCommentsAsync(task.GroupId, task.CreatedBy, userId.Value, cancellationToken))
                {
                    return StatusCode(403, new { success = false, message = "You do not have permission to comment on this task." });
                }

                if (existing.UserId != userId.Value)
                {
                    return StatusCode(403, new { success = false, message = "You do not have permission to edit this comment." });
                }

                var comment = await _context.TaskComments
                    .FirstAsync(c => c.Id == commentId, cancellationToken);

                comment.CommentText = dto.CommentText!.Trim();
                comment.UpdatedAt = AppClock.Now;
                await _context.SaveChangesAsync(cancellationToken);

                var authorName = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId.Value)
                    .Select(u => ((u.FirstName ?? "") + " " + (u.LastName ?? "")).Trim())
                    .FirstOrDefaultAsync(cancellationToken);

                return Ok(new
                {
                    success = true,
                    message = "Comment updated successfully.",
                    data = CommentView(comment, authorName, userId.Value)
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "An internal server error occurred." });
            }
        }

        [HttpDelete("comments/{commentId:int}")]
        public async Task<IActionResult> DeleteTaskComment(int commentId, CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var existing = await _context.TaskComments
                    .AsNoTracking()
                    .Where(c => c.Id == commentId)
                    .Select(c => new { c.Id, c.TaskId, c.UserId })
                    .FirstOrDefaultAsync(cancellationToken);

                if (existing == null)
                {
                    return NotFound(new { success = false, message = "Comment not found." });
                }

                var task = await _context.Tasks
                    .AsNoTracking()
                    .Where(t => t.Id == existing.TaskId)
                    .Select(t => new { t.Id, t.GroupId, t.CreatedBy })
                    .FirstOrDefaultAsync(cancellationToken);

                if (task == null)
                {
                    return NotFound(new { success = false, message = "Task not found." });
                }

                if (!await CanAccessTaskCommentsAsync(task.GroupId, task.CreatedBy, userId.Value, cancellationToken))
                {
                    return StatusCode(403, new { success = false, message = "You do not have permission to comment on this task." });
                }

                if (existing.UserId != userId.Value)
                {
                    return StatusCode(403, new { success = false, message = "You do not have permission to delete this comment." });
                }

                var comment = await _context.TaskComments
                    .FirstAsync(c => c.Id == commentId, cancellationToken);

                _context.TaskComments.Remove(comment);
                await _context.SaveChangesAsync(cancellationToken);

                return Ok(new
                {
                    success = true,
                    message = "Comment deleted successfully."
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new { success = false, message = "An internal server error occurred." });
            }
        }

        [HttpGet("group/{groupId}/dashboard")]
        public async Task<IActionResult> GetGroupDashboard(int groupId)
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;

                if (!int.TryParse(userIdClaim, out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        message = "Invalid user authentication."
                    });
                }

                var group = await _context.GroupsUsers
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new
                    {
                        message = "Group not found."
                    });
                }

                var isMember = await _context.GroupMembers
                    .AnyAsync(gm =>
                        gm.GroupId == groupId &&
                        gm.UserId == currentUserId);

                var isCreator = group.CreatedBy == currentUserId;

                if (!isMember && !isCreator)
                {
                    return Forbid();
                }

                var nowPkt = AppClock.Now;

                var members = await (
                    from gm in _context.GroupMembers
                    join u in _context.Users
                        on gm.UserId equals u.Id into userJoin
                    from u in userJoin.DefaultIfEmpty()
                    where gm.GroupId == groupId &&
                          (!gm.IsTemporary ||
                           (gm.ExpiresAtUtc != null && gm.ExpiresAtUtc > nowPkt))
                    select new
                    {
                        id = gm.Id,
                        userId = gm.UserId,
                        name = u != null
                            ? (!string.IsNullOrWhiteSpace(gm.Name)
                                ? gm.Name
                                : (u.FirstName + " " + u.LastName).Trim())
                            : gm.Name,
                        phone = u != null
                            ? u.PhoneNumber
                            : gm.Phone,
                        role = gm.Role,
                        isRegistered = gm.UserId != null,

                        // Temporary membership: the dashboard renders the same
                        // countdown badge as the member screen.
                        isTemporary = gm.IsTemporary,
                        expiresAtUtc = gm.ExpiresAtUtc,
                        hoursRemaining = (!gm.IsTemporary || gm.ExpiresAtUtc == null)
                            ? (int?)null
                            : (int?)EF.Functions.DateDiffHour(nowPkt, gm.ExpiresAtUtc.Value)
                    }
                ).ToListAsync();

                // Feature 8 privacy: any task with a nearest-member assignment process
                // is PRIVATE. Only the task creator and the currently selected / assigned
                // member may see it. Everyone else (including declined, timed-out, and
                // uncontacted members) never sees it in their dashboard.
                var hiddenNearestTaskIds = await _context.TaskAssignmentProcesses.AsNoTracking()
                    .Where(p => p.GroupId == groupId &&
                                p.Task.CreatedBy != currentUserId &&
                                (p.Task.AssignedTo != null
                                    ? p.Task.AssignedTo != currentUserId
                                    : p.CurrentMemberUserId != currentUserId))
                    .Select(p => p.TaskId)
                    .Distinct()
                    .ToListAsync();

                var tasks = await (
                    from t in _context.Tasks
                    join creator in _context.Users
                        on t.CreatedBy equals creator.Id into creatorJoin
                    from creator in creatorJoin.DefaultIfEmpty()

                    join assigned in _context.Users
                        on t.AssignedTo equals assigned.Id into assignedJoin
                    from assigned in assignedJoin.DefaultIfEmpty()

                    where t.GroupId == groupId && !hiddenNearestTaskIds.Contains(t.Id)

                    select new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        isTimeBased = t.IsTimeBased,

                        dueDate = t.DueDate,
                        dueTime = t.DueTime,

                        // -------- task priority (personal & group) --------
                        // Every member of the group sees the same value; the
                        // badge in the dashboard is rendered from this field.
                        priority = t.Priority,
                        priorityWeight = t.Priority == "High" ? 3
                            : t.Priority == "Medium" ? 2 : 1,

                        groupId = t.GroupId,

                        createdBy = t.CreatedBy,
                        createdByName = creator != null
                            ? (creator.FirstName + " " + creator.LastName).Trim()
                            : "",

                        assignedTo = t.AssignedTo,
                        assignedToName = assigned != null
                            ? (assigned.FirstName + " " + assigned.LastName).Trim()
                            : "",

                        status = t.Status,

                        latitude = t.Latitude,
                        longitude = t.Longitude,

                        geofenceRadiusMeters =
                            t.GeofenceRadiusMeters,

                        geofenceEnabled =
                            t.GeofenceEnabled,

                        isGroupArrival = t.IsGroupArrival,
                        groupArrivalStatus = t.GroupArrivalStatus,
                        destinationName = t.DestinationName,
                        destinationAddress = t.DestinationAddress,
                        requiredCount = _context.TaskRequiredMembers.Count(m => m.TaskId == t.Id),
                        arrivedCount = _context.TaskRequiredMembers.Count(m => m.TaskId == t.Id && m.HasArrived),

                        createdAt = t.CreatedAt,
                        updatedAt = t.UpdatedAt,

                        // -------- recurring group task flags (additive) --------
                        recurrenceSeriesId = t.RecurrenceSeriesId,
                        occurrenceDate = t.OccurrenceDate,
                        isRecurring = t.RecurrenceSeriesId != null,
                        recurrenceType = t.RecurrenceSeries == null
                            ? null
                            : t.RecurrenceSeries.RecurrenceType
                    }
                )
                // High priority tasks first, then the newest task on top
                // (the previous behaviour) inside each priority band.
                .OrderByDescending(t => t.priorityWeight)
                .ThenByDescending(t => t.createdAt)
                .ToListAsync();

                var taskIds = tasks
                    .Select(t => t.id)
                    .ToList();

                var mentions = await (
                    from tm in _context.TaskMentions
                    join u in _context.Users
                        on tm.MentionedUserId equals u.Id
                    where taskIds.Contains(tm.TaskId)
                    select new
                    {
                        taskId = tm.TaskId,
                        mentionedUserId = tm.MentionedUserId,
                        mentionedUserName =
                            (u.FirstName + " " + u.LastName).Trim(),
                        mentionedAt = tm.MentionedAt
                    }
                ).ToListAsync();

                var activityRows = await (
                    from n in _context.Notifications
                    join s in _context.Users
                        on n.SenderId equals s.Id into senderJoin
                    from s in senderJoin.DefaultIfEmpty()
                    where n.TaskId != null && taskIds.Contains(n.TaskId.Value) // TaskId nullable since group attendance (attendance notifications have no task)
                                                                               // Feature 8 privacy (spec §4): offer alerts belong to
                                                                               // the ONE current recipient (their own notifications
                                                                               // list and the dashboard banner); the shared group
                                                                               // activity feed must never expose them. The exhausted
                                                                               // alert is for the creator/admin status card only.
                          && n.Type != TODOLISTAPI.Services.TaskAssignmentService.NotificationOfferType
                          && n.Type != TODOLISTAPI.Services.TaskAssignmentService.NotificationExhaustedType
                    orderby n.SentAt descending
                    select new
                    {
                        id = n.Id,
                        taskId = n.TaskId,
                        taskTitle = n.Task.Title,
                        type = n.Type,
                        message = n.Message,
                        senderId = n.SenderId,
                        senderName = s != null
                            ? (s.FirstName + " " + s.LastName).Trim()
                            : null,
                        isRead = n.IsRead,
                        sentAt = n.SentAt
                    })
                    .Take(60)
                    .ToListAsync();

                var creatorNameByTaskId = tasks
                    .Where(t => !string.IsNullOrWhiteSpace(t.createdByName))
                    .ToDictionary(t => t.id, t => t.createdByName);

                var recentActivity = activityRows
                    .GroupBy(a => new
                    {
                        a.taskId,
                        a.type,
                        a.senderId,
                        a.message
                    })
                    .Select(g => g.First())
                    .OrderByDescending(a => a.sentAt)
                    .Take(15)
                    // Shared-feed wording: always use the actual task creator's name
                    // for TaskCreated rows (falling back to senderName if unavailable).
                    .Select(a =>
                    {
                        var taskCreatorName = a.taskId.HasValue && creatorNameByTaskId.TryGetValue(a.taskId.Value, out var name)
                            ? name
                            : a.senderName;

                        return new
                        {
                            a.id,
                            a.taskId,
                            a.taskTitle,
                            a.type,
                            message = a.type == "TaskCreated" && !string.IsNullOrWhiteSpace(taskCreatorName)
                                ? $"{taskCreatorName} created the task \"{a.taskTitle}\"."
                                : a.message,
                            a.senderId,
                            senderName = a.type == "TaskCreated" && !string.IsNullOrWhiteSpace(taskCreatorName)
                                ? taskCreatorName
                                : a.senderName,
                            a.isRead,
                            a.sentAt
                        };
                    })
                    .ToList();

                var taskResult = tasks.Select(t => new
                {
                    t.id,
                    t.title,
                    t.description,
                    t.isTimeBased,
                    t.dueDate,
                    t.dueTime,

                    // -------- task priority (personal & group) --------
                    // Carried through this projection so the dashboard
                    // badge renders — the query above already selects
                    // these; dropping them here was why group tasks
                    // never showed a priority badge.
                    t.priority,
                    t.priorityWeight,

                    t.groupId,
                    t.createdBy,
                    t.createdByName,
                    t.assignedTo,
                    t.assignedToName,
                    t.status,
                    t.latitude,
                    t.longitude,
                    t.geofenceRadiusMeters,
                    t.geofenceEnabled,
                    t.isGroupArrival,
                    t.groupArrivalStatus,
                    t.destinationName,
                    t.destinationAddress,
                    t.requiredCount,
                    t.arrivedCount,
                    t.createdAt,
                    t.updatedAt,
                    t.recurrenceSeriesId,
                    t.occurrenceDate,
                    t.isRecurring,
                    t.recurrenceType,

                    mentions = mentions
                        .Where(m => m.taskId == t.id)
                        .Select(m => new
                        {
                            m.mentionedUserId,
                            m.mentionedUserName,
                            m.mentionedAt
                        })
                        .ToList()
                }).ToList();

                var pendingCount = taskResult.Count(t =>
                    !string.Equals(
                        t.status,
                        "Done",
                        StringComparison.OrdinalIgnoreCase));

                var completedCount = taskResult.Count(t =>
                    string.Equals(
                        t.status,
                        "Done",
                        StringComparison.OrdinalIgnoreCase));

                // Task 4: blocked-state fields on every dashboard task
                // plus a blockedTasks count. Stored statuses and the
                // existing pending/completed counts are untouched —
                // a blocked task is still a pending task.
                var dashboardDependencyInfos = await _dependencies.GetInfosAsync(
                    taskResult.Select(t => t.id).ToList(), false, HttpContext.RequestAborted);

                // A closed task is never blocked. The dependency service already
                // leaves out "Done"; also leave out the other closed statuses.
                string[] closedStatuses = { "Completed", "Cancelled", "Ignored" };
                foreach (var closed in taskResult.Where(t =>
                    closedStatuses.Contains(t.status, StringComparer.OrdinalIgnoreCase)))
                {
                    if (dashboardDependencyInfos.TryGetValue(closed.id, out var info))
                    {
                        info.IsBlocked = false;
                        info.BlockedReason = null;
                    }
                }

                var enrichedTaskResult = TaskDependencyService.Enrich(
                    taskResult, t => t.id, dashboardDependencyInfos);
                var blockedTaskCount = dashboardDependencyInfos.Values.Count(info => info.IsBlocked);

                return Ok(new
                {
                    groupId = group.Id,
                    groupName = group.Name,
                    isCreator = isCreator,
                    createdBy = group.CreatedBy,

                    totalMembers = members.Count,

                    members = members,

                    totalTasks = taskResult.Count,

                    pendingTasks = pendingCount,

                    completedTasks = completedCount,

                    blockedTasks = blockedTaskCount,

                    tasks = enrichedTaskResult,

                    recentActivity = recentActivity
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    "GetGroupDashboard Error: " +
                    ex.ToString());

                return StatusCode(500, new
                {
                    message = "Failed to load group dashboard.",
                    error = "An internal server error occurred."
                });
            }
        }

        [HttpPost("group/{id}/leave")]
        public async Task<IActionResult> LeaveGroup(int id)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var group = await _context.GroupsUsers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == id);

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        code = "GROUP_NOT_FOUND",
                        message = "Group not found."
                    });
                }

                if (group.CreatedBy == userId.Value)
                {
                    return BadRequest(new
                    {
                        success = false,
                        code = "CREATOR_CANNOT_LEAVE",
                        message = "The group creator cannot exit. Delete the group instead."
                    });
                }

                var isMember = await _context.GroupMembers
                    .AnyAsync(m => m.GroupId == id && m.UserId == userId.Value);

                if (!isMember)
                {
                    return NotFound(new
                    {
                        success = false,
                        code = "NOT_A_MEMBER",
                        message = "You are not a member of this group."
                    });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync();

                await _context.Tasks
                    .Where(t => t.GroupId == id &&
                                t.AssignedTo == userId.Value &&
                                t.Status != "Done")
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.AssignedTo, (int?)null)
                        .SetProperty(t => t.UpdatedAt, AppClock.Now));

                await _context.GroupMembers
                    .Where(m => m.GroupId == id && m.UserId == userId.Value)
                    .ExecuteDeleteAsync();

                await transaction.CommitAsync();

                return Ok(new
                {
                    success = true,
                    message = "You left the group.",
                    groupId = id
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("LeaveGroup Error: " + ex.Message);
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to leave group."
                });
            }
        }

        // ############################################################
        // ##  RECURRING TASKS                                       ##
        // ##                                                        ##
        // ##  A series is created by POST api/Managment/task (or    ##
        // ##  PUT api/Managment/{id}) with a RecurrenceType, and    ##
        // ##  occurrences are generated by POST api/Task/{id}/done.  ##
        // ##  The endpoints below only MANAGE the rule.             ##
        // ############################################################

        // ============================================================
        // GET: api/Task/recurrence/{seriesId}
        // Recurrence information for one series.
        // Visible to the owner, an assignee, and group members.
        // ============================================================
        [HttpGet("recurrence/{seriesId:int}")]
        public async Task<IActionResult> GetRecurrence(int seriesId)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var series = await _context.TaskRecurrences
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == seriesId);

                if (series == null)
                {
                    return NotFound(new { success = false, message = "Recurring task not found." });
                }

                if (!await _recurrence.CanViewAsync(series, userId.Value, HttpContext.RequestAborted))
                {
                    return StatusCode(403, new { success = false, message = "You do not have access to this recurring task." });
                }

                var canManage = await _recurrence.CanManageAsync(series, userId.Value, HttpContext.RequestAborted);

                var counts = await _context.Tasks
                    .Where(t => t.RecurrenceSeriesId == series.Id)
                    .GroupBy(t => t.Status)
                    .Select(g => new { status = g.Key, count = g.Count() })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    message = "Recurrence fetched successfully.",
                    data = new
                    {
                        seriesId = series.Id,
                        recurrenceType = series.RecurrenceType,
                        daysOfWeek = TaskRecurrenceService.ParseDays(series.DaysOfWeek),
                        dayOfMonth = series.DayOfMonth,
                        description = TaskRecurrenceService.Describe(
                            series.RecurrenceType, series.DaysOfWeek, series.DayOfMonth),
                        isActive = series.IsActive,
                        isTimeBased = series.IsTimeBased,
                        dueTime = series.DueTime,
                        startDate = series.StartDate,
                        nextOccurrenceDate = series.NextOccurrenceDate,
                        title = series.Title,
                        descriptionText = series.Description,
                        groupId = series.GroupId,
                        createdBy = series.CreatedBy,
                        assignedTo = series.AssignedTo,
                        createdAt = series.CreatedAt,
                        updatedAt = series.UpdatedAt,
                        stoppedAt = series.StoppedAt,
                        stoppedBy = series.StoppedBy,
                        canManage,
                        occurrenceCounts = counts
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetRecurrence Error: " + ex.Message);
                return StatusCode(500, new { success = false, message = "Failed to fetch recurrence." });
            }
        }

        // ============================================================
        // GET: api/Task/recurrence/{seriesId}/history
        // Every occurrence of the series, newest first. Completed ones stay
        // here forever — stopping recurrence never deletes history.
        // ============================================================
        [HttpGet("recurrence/{seriesId:int}/history")]
        public async Task<IActionResult> GetRecurrenceHistory(int seriesId)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var series = await _context.TaskRecurrences
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == seriesId);

                if (series == null)
                {
                    return NotFound(new { success = false, message = "Recurring task not found." });
                }

                if (!await _recurrence.CanViewAsync(series, userId.Value, HttpContext.RequestAborted))
                {
                    return StatusCode(403, new { success = false, message = "You do not have access to this recurring task." });
                }

                var occurrences = await _context.Tasks
                    .AsNoTracking()
                    .Where(t => t.RecurrenceSeriesId == series.Id)
                    .OrderByDescending(t => t.OccurrenceDate)
                    .ThenByDescending(t => t.Id)
                    .Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        status = t.Status,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        isTimeBased = t.IsTimeBased,
                        occurrenceDate = t.OccurrenceDate,
                        groupId = t.GroupId,
                        createdBy = t.CreatedBy,
                        assignedTo = t.AssignedTo,
                        createdAt = t.CreatedAt,
                        updatedAt = t.UpdatedAt
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    message = "Recurring task history fetched successfully.",
                    count = occurrences.Count,
                    description = TaskRecurrenceService.Describe(
                        series.RecurrenceType, series.DaysOfWeek, series.DayOfMonth),
                    isActive = series.IsActive,
                    data = occurrences
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetRecurrenceHistory Error: " + ex.Message);
                return StatusCode(500, new { success = false, message = "Failed to fetch recurring task history." });
            }
        }

        // ============================================================
        // PUT: api/Task/recurrence/{seriesId}
        // Changes the RULE. Future occurrences follow the new schedule;
        // completed / already generated occurrences are left alone.
        // ============================================================
        [HttpPut("recurrence/{seriesId:int}")]
        public async Task<IActionResult> UpdateRecurrence(int seriesId, [FromBody] UpdateRecurrenceRequest request)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                if (request == null)
                {
                    return BadRequest(new { success = false, message = "Request body is required." });
                }

                var series = await _context.TaskRecurrences
                    .FirstOrDefaultAsync(s => s.Id == seriesId);

                if (series == null)
                {
                    return NotFound(new { success = false, message = "Recurring task not found." });
                }

                if (!await _recurrence.CanManageAsync(series, userId.Value, HttpContext.RequestAborted))
                {
                    return StatusCode(403, new { success = false, message = "Only the task owner or a group member can change this recurrence." });
                }

                var recurrenceType = TaskRecurrenceService.NormaliseType(request.RecurrenceType);

                if (recurrenceType == null)
                {
                    return BadRequest(new { success = false, message = "RecurrenceType must be Daily, Weekly or Monthly." });
                }

                if (recurrenceType.Length == 0)
                {
                    return BadRequest(new { success = false, message = "Use POST api/Task/recurrence/{id}/stop to stop a recurrence." });
                }

                var days = (request.DaysOfWeek ?? new List<int>())
                    .Distinct()
                    .OrderBy(day => day)
                    .ToList();

                var ruleError = TaskRecurrenceService.ValidateRule(recurrenceType, days, request.DayOfMonth);

                if (ruleError != null)
                {
                    return BadRequest(new { success = false, message = ruleError });
                }

                if (request.DueTime.HasValue && !series.IsTimeBased)
                {
                    return BadRequest(new { success = false, message = "A non-time-based recurring task cannot have a due time." });
                }

                var now = AppClock.Now;

                series.RecurrenceType = recurrenceType;
                series.DaysOfWeek = recurrenceType == TaskRecurrenceTypes.Weekly
                    ? TaskRecurrenceService.FormatDays(days)
                    : null;
                series.DayOfMonth = recurrenceType == TaskRecurrenceTypes.Monthly
                    ? request.DayOfMonth
                    : null;

                // Optional template edits — they only affect what FUTURE
                // occurrences are built from.
                if (!string.IsNullOrWhiteSpace(request.Title))
                {
                    if (request.Title.Trim().Length > 300)
                    {
                        return BadRequest(new { success = false, message = "Title must be 300 characters or fewer." });
                    }

                    series.Title = request.Title.Trim();
                }

                if (request.Description != null)
                {
                    series.Description = request.Description.Trim();
                }

                if (series.IsTimeBased)
                {
                    series.DueTime = request.DueTime ?? series.DueTime;
                }

                // Editing the rule always leaves the series running.
                series.IsActive = true;
                series.StoppedAt = null;
                series.StoppedBy = null;
                series.UpdatedAt = now;

                var latest = await _recurrence.LatestOccurrenceDateAsync(series.Id, HttpContext.RequestAborted);

                series.NextOccurrenceDate = TaskRecurrenceService.NextDate(
                    series.RecurrenceType,
                    series.DaysOfWeek,
                    series.DayOfMonth,
                    latest ?? DateOnly.FromDateTime(now),
                    DateOnly.FromDateTime(now).AddDays(1));

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Recurrence updated. Future occurrences follow the new schedule.",
                    data = new
                    {
                        seriesId = series.Id,
                        recurrenceType = series.RecurrenceType,
                        daysOfWeek = TaskRecurrenceService.ParseDays(series.DaysOfWeek),
                        dayOfMonth = series.DayOfMonth,
                        description = TaskRecurrenceService.Describe(
                            series.RecurrenceType, series.DaysOfWeek, series.DayOfMonth),
                        isActive = series.IsActive,
                        nextOccurrenceDate = series.NextOccurrenceDate,
                        title = series.Title,
                        dueTime = series.DueTime
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("UpdateRecurrence Error: " + ex.Message);
                return StatusCode(500, new { success = false, message = "Failed to update recurrence." });
            }
        }

        // ============================================================
        // POST: api/Task/recurrence/{seriesId}/stop
        // Marks the series inactive. Nothing is deleted: completed
        // occurrences stay in history and a pending occurrence keeps its
        // place in the normal task workflow.
        // ============================================================
        [HttpPost("recurrence/{seriesId:int}/stop")]
        public async Task<IActionResult> StopRecurrence(int seriesId)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                var series = await _context.TaskRecurrences
                    .FirstOrDefaultAsync(s => s.Id == seriesId);

                if (series == null)
                {
                    return NotFound(new { success = false, message = "Recurring task not found." });
                }

                if (!await _recurrence.CanManageAsync(series, userId.Value, HttpContext.RequestAborted))
                {
                    return StatusCode(403, new { success = false, message = "Only the task owner or a group member can stop this recurrence." });
                }

                if (!series.IsActive)
                {
                    return Ok(new
                    {
                        success = true,
                        message = "This recurrence is already stopped.",
                        data = new { seriesId = series.Id, isActive = false }
                    });
                }

                series.IsActive = false;
                series.StoppedAt = AppClock.Now;
                series.StoppedBy = userId.Value;
                series.NextOccurrenceDate = null;
                series.UpdatedAt = AppClock.Now;

                await _context.SaveChangesAsync();

                var pendingCount = await _context.Tasks.CountAsync(t =>
                    t.RecurrenceSeriesId == series.Id &&
                    (t.Status == "Pending" || t.Status == "Snoozed"));

                return Ok(new
                {
                    success = true,
                    message = "Recurrence stopped. Existing tasks and history were kept.",
                    data = new
                    {
                        seriesId = series.Id,
                        isActive = false,
                        pendingOccurrences = pendingCount
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("StopRecurrence Error: " + ex.Message);
                return StatusCode(500, new { success = false, message = "Failed to stop recurrence." });
            }
        }

        // ============================================================
        // POST: api/Task/recurrence/{seriesId}/resume
        // Switches a stopped series back on and, when the series currently
        // has no pending occurrence, creates the next one. Duplicate-proof:
        // the unique index means a series can never own two occurrences for
        // the same date.
        // ============================================================
        [HttpPost("recurrence/{seriesId:int}/resume")]
        public async Task<IActionResult> ResumeRecurrence(int seriesId)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);

                var series = await _context.TaskRecurrences
                    .FirstOrDefaultAsync(s => s.Id == seriesId);

                if (series == null)
                {
                    return NotFound(new { success = false, message = "Recurring task not found." });
                }

                if (!await _recurrence.CanManageAsync(series, userId.Value, HttpContext.RequestAborted))
                {
                    return StatusCode(403, new { success = false, message = "Only the task owner or a group member can resume this recurrence." });
                }

                var now = AppClock.Now;
                var today = DateOnly.FromDateTime(now);

                series.IsActive = true;
                series.StoppedAt = null;
                series.StoppedBy = null;
                series.UpdatedAt = now;

                var latest = await _recurrence.LatestOccurrenceDateAsync(series.Id, HttpContext.RequestAborted);

                var nextDate = TaskRecurrenceService.NextDate(
                    series.RecurrenceType,
                    series.DaysOfWeek,
                    series.DayOfMonth,
                    latest ?? today,
                    today.AddDays(1));

                series.NextOccurrenceDate = nextDate;

                await _context.SaveChangesAsync();

                // Only create an occurrence when the series has nothing open,
                // otherwise resuming would duplicate the pending task.
                var hasOpenOccurrence = await _context.Tasks.AnyAsync(t =>
                    t.RecurrenceSeriesId == series.Id &&
                    (t.Status == "Pending" || t.Status == "Snoozed"));

                Models.Task? generated = null;

                if (!hasOpenOccurrence)
                {
                    generated = await _recurrence.GenerateForDateAsync(series, nextDate, HttpContext.RequestAborted);
                }

                await transaction.CommitAsync();

                return Ok(new
                {
                    success = true,
                    message = generated == null
                        ? "Recurrence resumed. The next occurrence will be created when the current one is completed."
                        : "Recurrence resumed and the next occurrence was scheduled.",
                    data = new
                    {
                        seriesId = series.Id,
                        isActive = true,
                        nextOccurrenceDate = series.NextOccurrenceDate,
                        generatedOccurrence = generated == null ? null : new
                        {
                            id = generated.Id,
                            dueDate = generated.DueDate,
                            dueTime = generated.DueTime,
                            status = generated.Status
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("ResumeRecurrence Error: " + ex.Message);
                return StatusCode(500, new { success = false, message = "Failed to resume recurrence." });
            }
        }

        // ============================================================
        // FEATURE 5: EXPORT TASK REPORTS (PERSONAL + GROUP)
        // ============================================================

        [HttpGet("reports/personal")]
        public async Task<IActionResult> GetPersonalTaskReport(
            [FromQuery] string? startDate,
            [FromQuery] string? endDate,
            [FromQuery] string? status)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                if (!DateOnly.TryParse(startDate, out var start) ||
                    !DateOnly.TryParse(endDate, out var end))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Valid startDate and endDate (YYYY-MM-DD) are required."
                    });
                }

                if (end < start)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "End date cannot be earlier than start date."
                    });
                }

                var user = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId.Value)
                    .Select(u => new { u.FirstName, u.LastName })
                    .FirstOrDefaultAsync();

                var userName = user != null
                    ? ((user.FirstName ?? "") + " " + (user.LastName ?? "")).Trim()
                    : "User";

                if (string.IsNullOrWhiteSpace(userName))
                {
                    userName = "User";
                }

                var query = _context.Tasks
                    .AsNoTracking()
                    .Where(t =>
                        t.GroupId == null &&
                        (
                            t.AssignedTo == userId.Value ||
                            (t.AssignedTo == null && t.CreatedBy == userId.Value)
                        ) &&
                        (
                            (t.DueDate != null && t.DueDate >= start && t.DueDate <= end) ||
                            (t.DueDate == null &&
                             DateOnly.FromDateTime(t.CreatedAt) >= start &&
                             DateOnly.FromDateTime(t.CreatedAt) <= end)
                        ));

                var normalizedStatus = (status ?? "").Trim();
                if (!string.IsNullOrEmpty(normalizedStatus) &&
                    !normalizedStatus.Equals("All", StringComparison.OrdinalIgnoreCase) &&
                    !normalizedStatus.Equals("All Statuses", StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(t => t.Status.ToLower() == normalizedStatus.ToLower());
                }

                var tasks = await query
                    .OrderBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime)
                    .Select(t => new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        status = t.Status,
                        assignee = userName,
                        isTimeBased = t.IsTimeBased,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        isLocationBased = t.Latitude != null && t.Longitude != null
                    })
                    .ToListAsync();

                var summary = new
                {
                    total = tasks.Count,
                    completed = tasks.Count(t => string.Equals(t.status, "Done", StringComparison.OrdinalIgnoreCase) || string.Equals(t.status, "Completed", StringComparison.OrdinalIgnoreCase)),
                    pending = tasks.Count(t => string.Equals(t.status, "Pending", StringComparison.OrdinalIgnoreCase)),
                    snoozed = tasks.Count(t => string.Equals(t.status, "Snoozed", StringComparison.OrdinalIgnoreCase)),
                    cancelled = tasks.Count(t => string.Equals(t.status, "Cancelled", StringComparison.OrdinalIgnoreCase)),
                    expired = tasks.Count(t => string.Equals(t.status, "Expired", StringComparison.OrdinalIgnoreCase))
                };

                return Ok(new
                {
                    success = true,
                    reportType = "Personal",
                    title = "Personal Task Report",
                    groupName = (string?)null,
                    generatedAt = AppClock.Now,
                    startDate = start,
                    endDate = end,
                    statusFilter = string.IsNullOrEmpty(normalizedStatus) ? "All" : normalizedStatus,
                    summary,
                    tasks
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to generate personal task report."
                });
            }
        }

        [HttpGet("reports/group/{groupId:int}")]
        public async Task<IActionResult> GetGroupTaskReport(
            int groupId,
            [FromQuery] string? startDate,
            [FromQuery] string? endDate,
            [FromQuery] string? status)
        {
            try
            {
                var userId = GetCurrentUserId();
                if (userId == null)
                {
                    return Unauthorized(new { success = false, message = "User is not authenticated." });
                }

                if (!DateOnly.TryParse(startDate, out var start) ||
                    !DateOnly.TryParse(endDate, out var end))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Valid startDate and endDate (YYYY-MM-DD) are required."
                    });
                }

                if (end < start)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "End date cannot be earlier than start date."
                    });
                }

                var group = await _context.GroupsUsers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new { success = false, message = "Group not found." });
                }

                var nowPkt = AppClock.Now;
                var isCreator = group.CreatedBy == userId.Value;
                var isMember = await _context.GroupMembers
                    .Where(m => m.GroupId == groupId && m.UserId == userId.Value)
                    .WhereLive(nowPkt)
                    .AnyAsync();

                if (!isCreator && !isMember)
                {
                    return Forbid();
                }

                var query = _context.Tasks
                    .AsNoTracking()
                    .Where(t =>
                        t.GroupId == groupId &&
                        (
                            (t.DueDate != null && t.DueDate >= start && t.DueDate <= end) ||
                            (t.DueDate == null &&
                             DateOnly.FromDateTime(t.CreatedAt) >= start &&
                             DateOnly.FromDateTime(t.CreatedAt) <= end)
                        ));

                var normalizedStatus = (status ?? "").Trim();
                if (!string.IsNullOrEmpty(normalizedStatus) &&
                    !normalizedStatus.Equals("All", StringComparison.OrdinalIgnoreCase) &&
                    !normalizedStatus.Equals("All Statuses", StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(t => t.Status.ToLower() == normalizedStatus.ToLower());
                }

                var rawTasks = await (
                    from t in query
                    join assigned in _context.Users
                        on t.AssignedTo equals assigned.Id into assignedJoin
                    from assigned in assignedJoin.DefaultIfEmpty()
                    orderby t.DueDate, t.DueTime
                    select new
                    {
                        id = t.Id,
                        title = t.Title,
                        description = t.Description,
                        status = t.Status,
                        assignedFirst = assigned != null ? assigned.FirstName : null,
                        assignedLast = assigned != null ? assigned.LastName : null,
                        isTimeBased = t.IsTimeBased,
                        dueDate = t.DueDate,
                        dueTime = t.DueTime,
                        isLocationBased = t.Latitude != null && t.Longitude != null,
                        isGroupArrival = t.IsGroupArrival
                    })
                    .ToListAsync();

                var tasks = rawTasks.Select(t =>
                {
                    var assigneeName = ((t.assignedFirst ?? "") + " " + (t.assignedLast ?? "")).Trim();
                    return new
                    {
                        t.id,
                        t.title,
                        t.description,
                        t.status,
                        assignee = string.IsNullOrWhiteSpace(assigneeName) ? "Unassigned" : assigneeName,
                        t.isTimeBased,
                        t.dueDate,
                        t.dueTime,
                        t.isLocationBased,
                        t.isGroupArrival
                    };
                }).ToList();

                var summary = new
                {
                    total = tasks.Count,
                    completed = tasks.Count(t => string.Equals(t.status, "Done", StringComparison.OrdinalIgnoreCase) || string.Equals(t.status, "Completed", StringComparison.OrdinalIgnoreCase)),
                    pending = tasks.Count(t => string.Equals(t.status, "Pending", StringComparison.OrdinalIgnoreCase)),
                    snoozed = tasks.Count(t => string.Equals(t.status, "Snoozed", StringComparison.OrdinalIgnoreCase)),
                    cancelled = tasks.Count(t => string.Equals(t.status, "Cancelled", StringComparison.OrdinalIgnoreCase)),
                    expired = tasks.Count(t => string.Equals(t.status, "Expired", StringComparison.OrdinalIgnoreCase))
                };

                return Ok(new
                {
                    success = true,
                    reportType = "Group",
                    title = "Group Task Report",
                    groupName = group.Name,
                    generatedAt = AppClock.Now,
                    startDate = start,
                    endDate = end,
                    statusFilter = string.IsNullOrEmpty(normalizedStatus) ? "All" : normalizedStatus,
                    summary,
                    tasks
                });
            }
            catch (Exception)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to generate group task report."
                });
            }
        }
    }

    // ============================================================
    // Body of PUT api/Task/recurrence/{seriesId}
    // ============================================================
    public class UpdateRecurrenceRequest
    {
        public string? RecurrenceType { get; set; }

        [MaxLength(7)]
        public List<int>? DaysOfWeek { get; set; }

        public int? DayOfMonth { get; set; }

        [StringLength(300)]
        public string? Title { get; set; }

        public string? Description { get; set; }

        public TimeOnly? DueTime { get; set; }
    }

    public class SnoozeTaskRequest
    {
        public int MinutesToSnooze { get; set; }
    }

    /// <summary>
    /// Body of PUT api/Task/task/{id}/priority.
    /// Low | Medium | High (case-insensitive).
    /// </summary>
    public class UpdateTaskPriorityRequest
    {
        public string? Priority { get; set; }
    }

    /// <summary>
    /// Body of PUT api/Task/task/{id}/visibility.
    /// Everyone | MyGroups | Selected (case-insensitive).
    /// SelectedUserIds is only read when Visibility is Selected.
    /// </summary>
    public class UpdateTaskVisibilityRequest
    {
        public string? Visibility { get; set; }
        public List<int>? SelectedUserIds { get; set; }
    }

    public class MentionUserRequest
    {
        public List<int> MentionedUserIds { get; set; } = new List<int>();
    }
}




































































































//using Microsoft.AspNetCore.Authorization;
//using Microsoft.AspNetCore.Http;
//using Microsoft.AspNetCore.Mvc;
//using Microsoft.EntityFrameworkCore;
//using System.Security.Claims;
//using TODOLISTAPI.Models;

//namespace TODOLISTAPI.Controllers
//{
//    [Route("api/[controller]")]
//    [ApiController]
//    [Authorize]

//    public class TaskController : ControllerBase
//    {
//        private readonly TodoSmartAlertsContext _context;

//        public TaskController(TodoSmartAlertsContext context)
//        {
//            _context = context;
//        }

//        private int? GetCurrentUserId()
//        {
//            var claim =
//                User.FindFirstValue(ClaimTypes.NameIdentifier)
//                ?? User.FindFirstValue("UserId");

//            if (int.TryParse(claim, out int userId))
//            {
//                return userId;
//            }

//            return null;
//        }

//        [HttpPost("{id}/done")]
//        public async Task<IActionResult> MarkDone(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t =>
//                        t.Id == id &&
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ));

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (task.Status == "Done")
//                {
//                    return Ok(new
//                    {
//                        success = true,
//                        message = "Task is already marked as done.",
//                        taskId = task.Id,
//                        status = task.Status
//                    });
//                }

//                task.Status = "Done";
//                task.UpdatedAt = AppClock.Now;

//                var doneBy = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == userId.Value);

//                var doneByName = doneBy != null
//                    ? ($"{doneBy.FirstName} {doneBy.LastName}").Trim()
//                    : "Someone";

//                var doneReceivers = new List<int>();

//                if (task.GroupId != null)
//                {
//                    doneReceivers = await _context.GroupMembers
//                        .Where(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId != null &&
//                            m.UserId != userId.Value)
//                        .Select(m => m.UserId!.Value)
//                        .Distinct()
//                        .ToListAsync();
//                }
//                else
//                {
//                    int? otherParty =
//                        task.CreatedBy != userId.Value
//                            ? task.CreatedBy
//                            : task.AssignedTo;

//                    if (
//                        otherParty != null &&
//                        otherParty != userId.Value)
//                    {
//                        doneReceivers.Add(otherParty.Value);
//                    }
//                }

//                var forwardedDelivery = await _context.ForwardedTasks
//                    .Where(f =>
//                        f.OriginalTaskId == task.Id &&
//                        f.ForwardedTo == userId.Value)
//                    .OrderByDescending(f => f.ForwardedAt)
//                    .FirstOrDefaultAsync();

//                int? originalTaskIdForForwarder = null;

//                if (forwardedDelivery != null)
//                {

//                    originalTaskIdForForwarder = await _context.ForwardedTasks
//                        .Where(f =>
//                            f.ForwardedBy == forwardedDelivery.ForwardedBy &&
//                            f.ForwardedTo == forwardedDelivery.ForwardedTo &&
//                            f.Id < forwardedDelivery.Id &&
//                            f.OriginalTaskId != task.Id)
//                        .OrderByDescending(f => f.Id)
//                        .Select(f => (int?)f.OriginalTaskId)
//                        .FirstOrDefaultAsync();

//                    if (
//                        forwardedDelivery.ForwardedBy != userId.Value &&
//                        !doneReceivers.Contains(forwardedDelivery.ForwardedBy))
//                    {
//                        doneReceivers.Add(forwardedDelivery.ForwardedBy);
//                    }
//                }

//                if (doneReceivers.Count == 0)
//                {
//                    doneReceivers.Add(userId.Value);
//                }

//                foreach (var receiverId in doneReceivers)
//                {

//                    bool receiverIsForwarder =
//                        forwardedDelivery != null &&
//                        receiverId == forwardedDelivery.ForwardedBy &&
//                        receiverId != userId.Value;

//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
//                            ? originalTaskIdForForwarder.Value
//                            : task.Id,
//                        UserId = receiverId,
//                        SenderId = userId.Value,
//                        Type = "TaskDone",
//                        Message = receiverId == userId.Value
//                            ? $"You completed the task \"{task.Title}\"."
//                            : $"{doneByName} completed the task \"{task.Title}\".",
//                        IsRead = false,
//                        SentAt = AppClock.Now
//                    });
//                }

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task marked as done successfully.",
//                    taskId = task.Id,
//                    status = task.Status
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("groups")]
//        public async Task<IActionResult> GetGroups()
//        {
//            try
//            {

//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                var groups = await _context.GroupsUsers
//                    .Where(g => g.CreatedBy == userId.Value ||
//                                g.GroupMembers.Any(m => m.UserId == userId.Value))
//                    .Include(g => g.GroupMembers)
//                    .ThenInclude(m => m.User)
//                    .Select(g => new
//                    {
//                        id = g.Id,
//                        name = g.Name,
//                        createdBy = g.CreatedBy,
//                        createdAt = g.CreatedAt,
//                        memberCount = g.GroupMembers.Count(),
//                        members = g.GroupMembers.Select(m => new
//                        {
//                            id = m.Id,
//                            displayName = m.User != null
//                                ? (!string.IsNullOrWhiteSpace(m.Name)
//                                    ? m.Name
//                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
//                                : m.Name,
//                            name = m.User != null
//                                ? (!string.IsNullOrWhiteSpace(m.Name)
//                                    ? m.Name
//                                    : ((m.User.FirstName ?? "") + " " + (m.User.LastName ?? "")).Trim())
//                                : m.Name,
//                            phone = m.User != null ? m.User.PhoneNumber : m.Phone,
//                            role = m.Role,
//                            userId = m.UserId,
//                            isRegistered = m.UserId != null
//                        }).ToList()
//                    })
//                    .ToListAsync();

//                return Ok(new { success = true, message = "Groups loaded successfully.", data = groups });
//            }
//            catch (Exception)
//            {
//                return StatusCode(500, new { success = false, message = "Failed to load groups." });
//            }
//        }

//        [HttpGet("group")]
//        public async Task<IActionResult> GetGroupTasks([FromQuery] string? tab, [FromQuery] bool isTimeBased, [FromQuery] int groupId)
//        {
//            try
//            {

//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                bool canSeeGroup = await _context.GroupsUsers.AnyAsync(g =>
//                    g.Id == groupId &&
//                    (g.CreatedBy == userId.Value ||
//                     g.GroupMembers.Any(m => m.UserId == userId.Value)));
//                if (!canSeeGroup)
//                {
//                    return NotFound(new { success = false, message = "Group not found." });
//                }

//                var today = AppClock.Today;

//                IQueryable<Models.Task> query = _context.Tasks
//                    .AsNoTracking()
//                    .Where(x =>
//                        x.GroupId == groupId &&
//                        x.IsTimeBased == isTimeBased &&
//                        x.Status != "Done" &&
//                        x.Status != "Cancelled");

//                switch ((tab ?? "").ToLower())
//                {
//                    case "today":

//                        query = query.Where(x =>
//                            x.DueDate == today);

//                        break;

//                    case "pending":

//                        query = query.Where(x =>
//                            x.Status == "Pending" ||
//                            x.Status == "Snoozed");

//                        break;

//                    case "upcoming":

//                        query = query.Where(x =>
//                            x.DueDate > today);

//                        break;
//                }

//                var tasks = await query
//                    .OrderBy(x => x.DueDate)
//                    .ThenBy(x => x.DueTime)
//                    .Select(x => new
//                    {
//                        id = x.Id,
//                        title = x.Title,
//                        description = x.Description,
//                        dueDate = x.DueDate,
//                        dueTime = x.DueTime,
//                        isTimeBased = x.IsTimeBased,
//                        isCompleted = x.Status == "Done",
//                        status = x.Status,
//                        groupId = x.GroupId,
//                        createdBy = x.CreatedBy,
//                        assignedTo = x.AssignedTo,
//                        createdAt = x.CreatedAt,
//                        updatedAt = x.UpdatedAt
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Group tasks fetched successfully.",
//                    data = tasks
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("personal")]
//        public async Task<IActionResult> GetPersonalTasks(
//            [FromQuery] string? tab,
//            [FromQuery] bool isTimeBased)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var today = AppClock.Today;

//                IQueryable<Models.Task> query = _context.Tasks
//                    .AsNoTracking()
//                    .Where(t =>
//                        t.GroupId == null &&
//                        t.IsTimeBased == isTimeBased &&
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ) &&
//                        t.Status != "Done" &&
//                        t.Status != "Cancelled" &&
//                        t.Status != "Ignored");

//                switch ((tab ?? "").ToLower())
//                {
//                    case "today":

//                        query = query.Where(t =>
//                            t.DueDate == today);

//                        break;

//                    case "pending":

//                        query = query.Where(t =>
//                            t.Status == "Pending" ||
//                            t.Status == "Snoozed");

//                        break;

//                    case "upcoming":

//                        query = query.Where(t =>
//                            t.DueDate > today);

//                        break;

//                    case "":

//                        break;
//                }

//                var tasks = await query
//                    .OrderBy(t => t.DueDate)
//                    .ThenBy(t => t.DueTime)
//                    .Select(t => new
//                    {
//                        id = t.Id,

//                        title = t.Title,

//                        description = t.Description,

//                        dueDate = t.DueDate,

//                        dueTime = t.DueTime,

//                        isTimeBased = t.IsTimeBased,

//                        status = t.Status,

//                        isCompleted = false,

//                        groupId = t.GroupId,

//                        latitude = t.Latitude,

//                        longitude = t.Longitude,

//                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

//                        geofenceEnabled = t.GeofenceEnabled,

//                        isForwarded = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == t.Id &&
//                            f.ForwardedTo == userId.Value),

//                        forwardedByUserId = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (int?)f.ForwardedBy)
//                            .FirstOrDefault(),

//                        forwardedByName = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
//                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
//                            .FirstOrDefault(),

//                        forwardedAt = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (DateTime?)f.ForwardedAt)
//                            .FirstOrDefault(),

//                        hasForwards = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == t.Id &&
//                            f.ForwardedBy == userId.Value),

//                        forwardedToCount = _context.ForwardedTasks
//                            .Count(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedBy == userId.Value),

//                        forwardedDoneCount = _context.ForwardedTasks
//                            .Count(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedBy == userId.Value &&
//                                _context.ForwardedTasks.Any(d =>
//                                    d.ForwardedBy == userId.Value &&
//                                    d.ForwardedTo == f.ForwardedTo &&
//                                    d.Id > f.Id &&
//                                    _context.Tasks.Any(ct =>
//                                        ct.Id == d.OriginalTaskId &&
//                                        ct.CreatedBy == f.ForwardedTo &&
//                                        ct.AssignedTo == f.ForwardedTo &&
//                                        ct.Status == "Done"))),

//                        forwardedIgnoredCount = _context.ForwardedTasks
//                            .Count(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedBy == userId.Value &&
//                                _context.ForwardedTasks.Any(d =>
//                                    d.ForwardedBy == userId.Value &&
//                                    d.ForwardedTo == f.ForwardedTo &&
//                                    d.Id > f.Id &&
//                                    _context.Tasks.Any(ct =>
//                                        ct.Id == d.OriginalTaskId &&
//                                        ct.CreatedBy == f.ForwardedTo &&
//                                        ct.AssignedTo == f.ForwardedTo &&
//                                        ct.Status == "Ignored")))
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Personal dashboard tasks fetched successfully.",
//                    count = tasks.Count,
//                    data = tasks
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to fetch personal dashboard tasks.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("task/{id}")]
//        public async Task<IActionResult> GetTaskById(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var task = await _context.Tasks
//                    .AsNoTracking()
//                    .Where(t => t.Id == id)
//                    .Select(t => new
//                    {
//                        t.Id,
//                        t.Title,
//                        t.Description,
//                        t.IsTimeBased,
//                        t.DueDate,
//                        t.DueTime,
//                        t.GroupId,

//                        GroupName =
//                            t.Group != null
//                                ? t.Group.Name
//                                : null,

//                        t.CreatedBy,

//                        CreatedByName =
//                            ((t.CreatedByNavigation.FirstName ?? "") + " " +
//                             (t.CreatedByNavigation.LastName ?? "")).Trim(),

//                        t.AssignedTo,

//                        AssignedToName =
//                            t.AssignedToNavigation != null
//                                ? ((t.AssignedToNavigation.FirstName ?? "") + " " +
//                                   (t.AssignedToNavigation.LastName ?? "")).Trim()
//                                : null,

//                        t.Status,
//                        t.Latitude,
//                        t.Longitude,
//                        t.GeofenceRadiusMeters,
//                        t.GeofenceEnabled,
//                        t.CreatedAt,
//                        t.UpdatedAt
//                    })
//                    .FirstOrDefaultAsync();

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                bool allowed =
//                    task.CreatedBy == userId.Value ||
//                    task.AssignedTo == userId.Value ||
//                    (
//                        task.GroupId != null &&
//                        await _context.GroupMembers.AnyAsync(m =>
//                            m.GroupId == task.GroupId &&
//                            m.UserId == userId.Value)
//                    );

//                if (!allowed)
//                {
//                    return Forbid();
//                }

//                bool isTimeBased =
//                    task.IsTimeBased &&
//                    task.DueTime.HasValue;

//                bool hasPlace =
//                    task.Latitude != null &&
//                    task.Longitude != null;

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task fetched successfully.",
//                    data = new
//                    {
//                        id = task.Id,
//                        title = task.Title,
//                        description = task.Description,

//                        isTimeBased = isTimeBased,
//                        isLocationBased = hasPlace,

//                        isCompleted =
//                            string.Equals(
//                                task.Status,
//                                "Done",
//                                StringComparison.OrdinalIgnoreCase),

//                        status = task.Status,

//                        dueDate = task.DueDate,
//                        dueTime = task.DueTime,

//                        groupId = task.GroupId,
//                        groupName = task.GroupName,

//                        createdBy = task.CreatedBy,
//                        createdByName = task.CreatedByName,

//                        assignedTo = task.AssignedTo,
//                        assignedToName = task.AssignedToName,

//                        latitude = task.Latitude,
//                        longitude = task.Longitude,
//                        geofenceRadiusMeters = task.GeofenceRadiusMeters,
//                        geofenceEnabled = task.GeofenceEnabled,

//                        isForwarded = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == task.Id &&
//                            f.ForwardedTo == userId.Value),

//                        forwardedByUserId = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == task.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (int?)f.ForwardedBy)
//                            .FirstOrDefault(),

//                        forwardedByName = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == task.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
//                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
//                            .FirstOrDefault(),

//                        forwardedAt = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == task.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (DateTime?)f.ForwardedAt)
//                            .FirstOrDefault(),

//                        createdAt = task.CreatedAt,
//                        updatedAt = task.UpdatedAt
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine("GetTaskById Error: " + ex.Message);

//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to fetch task."
//                });
//            }
//        }

//        [HttpDelete("task/{id}")]
//        public async Task<IActionResult> DeleteTask(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t =>
//                        t.Id == id &&
//                        (t.AssignedTo == userId.Value || t.CreatedBy == userId.Value));

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                _context.Tasks.Remove(task);

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task deleted successfully.",
//                    taskId = id
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpDelete("group/{id}")]
//        public async Task<IActionResult> DeleteGroup(int id)
//        {
//            try
//            {

//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                var group = await _context.GroupsUsers
//                    .Include(g => g.Tasks)
//                    .Include(g => g.GroupMembers)
//                    .FirstOrDefaultAsync(g => g.Id == id);

//                if (group == null)
//                {
//                    return NotFound(new { success = false, message = "Group not found." });
//                }

//                if (group.CreatedBy != userId.Value)
//                {
//                    return Forbid();
//                }

//                if (group.Tasks != null && group.Tasks.Any())
//                {
//                    _context.Tasks.RemoveRange(group.Tasks);
//                }

//                if (group.GroupMembers != null && group.GroupMembers.Any())
//                {
//                    _context.GroupMembers.RemoveRange(group.GroupMembers);
//                }

//                _context.GroupsUsers.Remove(group);
//                await _context.SaveChangesAsync();

//                return Ok(new { success = true, message = "Group deleted successfully.", groupId = id });
//            }
//            catch (Exception)
//            {
//                return StatusCode(500, new { success = false, message = "Failed to delete group." });
//            }
//        }

//        [HttpPost("{id}/snooze")]
//        public async Task<IActionResult> SnoozeTask(
//            int id,
//            [FromBody] SnoozeTaskRequest request)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                if (request == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request body is required."
//                    });
//                }

//                if (request.MinutesToSnooze < 1 ||
//                    request.MinutesToSnooze > 1440)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "MinutesToSnooze must be between 1 and 1440."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(x =>
//                        x.Id == id &&
//                        (
//                            x.AssignedTo == userId.Value ||
//                            (
//                                x.AssignedTo == null &&
//                                x.CreatedBy == userId.Value
//                            )
//                        ));

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (task.Status == "Done")
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Completed task cannot be snoozed."
//                    });
//                }

//                if (task.DueDate == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Task has no due date."
//                    });
//                }

//                DateTime wakeTime =
//                    AppClock.Now.AddMinutes(request.MinutesToSnooze);

//                var snoozeLog = new SnoozeLog
//                {
//                    TaskId = task.Id,
//                    UserId = userId.Value,
//                    SnoozedAt = AppClock.Now,
//                    WakeAt = wakeTime
//                };

//                _context.SnoozeLogs.Add(snoozeLog);

//                task.UpdatedAt = AppClock.Now;

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message =
//                        $"Task snoozed for {request.MinutesToSnooze} minutes.",
//                    taskId = task.Id,
//                    wakeAt = wakeTime,
//                    dueDate = task.DueDate,
//                    dueTime = task.DueTime,
//                    status = task.Status
//                });
//            }
//            catch (Exception)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("clashes")]
//        public async Task<IActionResult> GetClashes()
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var tasks = await _context.Tasks
//                    .AsNoTracking()
//                    .Include(t => t.Group)
//                    .Where(t =>
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ) &&
//                        t.Status != "Done" &&
//                        t.Status != "Cancelled" &&
//                        t.DueDate != null &&
//                        t.DueTime != null &&
//                        t.IsTimeBased)
//                    .OrderBy(t => t.DueDate)
//                    .ThenBy(t => t.DueTime)
//                    .ToListAsync();

//                var clashGroups = tasks
//                    .GroupBy(t => new
//                    {
//                        t.DueDate,
//                        t.DueTime
//                    })
//                    .Where(g => g.Count() > 1)
//                    .ToList();

//                var result = clashGroups.Select(g => new
//                {
//                    dueDate = g.Key.DueDate,
//                    dueTime = g.Key.DueTime,

//                    tasks = g.Select(t => new
//                    {
//                        id = t.Id,
//                        title = t.Title,
//                        dueDate = t.DueDate,
//                        dueTime = t.DueTime,
//                        groupName =
//                            t.Group != null
//                                ? t.Group.Name
//                                : null
//                    })
//                });

//                return Ok(new
//                {
//                    success = true,
//                    data = result
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("geofences")]
//        public async Task<IActionResult> GetGeofences()
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var geofences = await _context.Tasks
//                    .AsNoTracking()
//                    .Include(t => t.Group)
//                    .Where(t =>
//                        (
//                            t.AssignedTo == userId.Value ||
//                            (
//                                t.AssignedTo == null &&
//                                t.CreatedBy == userId.Value
//                            )
//                        ) &&
//                        t.Status != "Done" &&
//                        t.Status != "Cancelled" &&
//                        t.GeofenceEnabled &&
//                        t.Latitude != null &&
//                        t.Longitude != null)
//                    .OrderBy(t => t.DueDate)
//                    .ThenBy(t => t.DueTime)
//                    .Select(t => new
//                    {
//                        id = t.Id,

//                        title = t.Title,

//                        description = t.Description,

//                        latitude = t.Latitude,

//                        longitude = t.Longitude,

//                        geofenceRadiusMeters = t.GeofenceRadiusMeters,

//                        status = t.Status,

//                        dueDate = t.DueDate,

//                        dueTime = t.DueTime,

//                        isTimeBased = t.IsTimeBased,

//                        groupName =
//                            t.Group != null
//                                ? t.Group.Name
//                                : null
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,

//                    message = "Geofence targets loaded successfully.",

//                    count = geofences.Count,

//                    data = geofences
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine("GetGeofences Error: " + ex.Message);

//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to load geofence targets."
//                });
//            }
//        }

//        [HttpGet("history")]
//        public async Task<IActionResult> GetTaskHistory(
//         [FromQuery] bool isTimeBased,
//         [FromQuery] bool? locationBased)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();

//                if (userId == null)
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "User is not authenticated."
//                    });
//                }

//                var memberGroupIds = _context.GroupMembers
//                    .Where(gm => gm.UserId == userId.Value)
//                    .Select(gm => (int?)gm.GroupId);

//                var createdGroupIds = _context.GroupsUsers
//                    .Where(g => g.CreatedBy == userId.Value)
//                    .Select(g => (int?)g.Id);

//                var baseQuery = _context.Tasks
//                    .AsNoTracking()
//                    .Where(t =>
//                        t.AssignedTo == userId.Value ||
//                        (
//                            t.AssignedTo == null &&
//                            t.CreatedBy == userId.Value
//                        ) ||
//                        (
//                            t.GroupId != null &&
//                            (memberGroupIds.Contains(t.GroupId) ||
//                             createdGroupIds.Contains(t.GroupId))
//                        ));

//                if (isTimeBased)
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == true);
//                }
//                else if (locationBased == true)
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == false &&
//                        t.Latitude != null &&
//                        t.Longitude != null);
//                }
//                else if (locationBased == false)
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == false &&
//                        t.Latitude == null &&
//                        t.Longitude == null);
//                }
//                else
//                {

//                    baseQuery = baseQuery.Where(t =>
//                        t.IsTimeBased == false);
//                }

//                var doneTasks = await baseQuery
//                    .Where(t =>
//                        t.Status == "Done")
//                    .OrderByDescending(t => t.DueDate)
//                    .ThenByDescending(t => t.DueTime)
//                    .Select(t => new
//                    {
//                        id = t.Id,
//                        title = t.Title,
//                        description = t.Description,
//                        dueDate = t.DueDate,
//                        dueTime = t.DueTime,
//                        isTimeBased = t.IsTimeBased,
//                        status = t.Status,
//                        isCompleted = true,
//                        groupId = t.GroupId,

//                        isLocationBased =
//                            t.Latitude != null &&
//                            t.Longitude != null,

//                        latitude = t.Latitude,
//                        longitude = t.Longitude,
//                        geofenceRadiusMeters = t.GeofenceRadiusMeters,
//                        geofenceEnabled = t.GeofenceEnabled,

//                        isForwarded = _context.ForwardedTasks.Any(f =>
//                            f.OriginalTaskId == t.Id &&
//                            f.ForwardedTo == userId.Value),

//                        forwardedByName = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => ((f.ForwardedByNavigation.FirstName ?? "") + " " +
//                                           (f.ForwardedByNavigation.LastName ?? "")).Trim())
//                            .FirstOrDefault(),

//                        forwardedAt = _context.ForwardedTasks
//                            .Where(f =>
//                                f.OriginalTaskId == t.Id &&
//                                f.ForwardedTo == userId.Value)
//                            .OrderByDescending(f => f.ForwardedAt)
//                            .Select(f => (DateTime?)f.ForwardedAt)
//                            .FirstOrDefault()
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Completed task history fetched successfully.",

//                    data = new
//                    {
//                        pending = Array.Empty<object>(),
//                        done = doneTasks,
//                        upcoming = Array.Empty<object>()
//                    },

//                    counts = new
//                    {
//                        pending = 0,
//                        done = doneTasks.Count,
//                        upcoming = 0
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to fetch task history.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("{id}/pick")]
//        public async Task<IActionResult> PickTask(int id)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (string.IsNullOrEmpty(userIdClaim))
//                    return Unauthorized(new { message = "User not authenticated." });

//                if (!int.TryParse(userIdClaim, out int userId))
//                    return Unauthorized(new { message = "Invalid user ID." });

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == id);

//                if (task == null)
//                    return NotFound(new { message = "Task not found." });

//                if (!task.GroupId.HasValue)
//                    return BadRequest(new { message = "This is not a group task." });

//                if (task.Status != "Pending")
//                    return BadRequest(new
//                    {
//                        message = "This task is no longer available."
//                    });

//                var member = await _context.GroupMembers
//                    .FirstOrDefaultAsync(m =>
//                        m.GroupId == task.GroupId.Value &&
//                        m.UserId == userId);

//                if (member == null)
//                    return Forbid();

//                var user = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == userId);

//                if (user == null)
//                    return Unauthorized();

//                task.AssignedTo = userId;

//                var userName = $"{user.FirstName} {user.LastName}".Trim();

//                var groupMemberUserIds = await _context.GroupMembers
//                    .Where(m =>
//                        m.GroupId == task.GroupId.Value &&
//                        m.UserId != null &&
//                        m.UserId != userId)
//                    .Select(m => m.UserId!.Value)
//                    .Distinct()
//                    .ToListAsync();

//                foreach (var receiverId in groupMemberUserIds)
//                {
//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = task.Id,
//                        UserId = receiverId,
//                        SenderId = userId,
//                        Type = "TaskPicked",
//                        Message = $"{userName} picked the task \"{task.Title}\".",
//                        IsRead = false,
//                        SentAt = AppClock.Now
//                    });
//                }

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task picked successfully.",
//                    taskId = task.Id,
//                    assignedTo = userId,
//                    assignedToName = userName
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    message = "Error while picking task.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("{id}/ignore")]
//        public async Task<IActionResult> IgnoreTask(int id)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (string.IsNullOrEmpty(userIdClaim))
//                    return Unauthorized(new { message = "User not authenticated." });

//                if (!int.TryParse(userIdClaim, out int userId))
//                    return Unauthorized(new { message = "Invalid user ID." });

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == id);

//                if (task == null)
//                    return NotFound(new { message = "Task not found." });

//                if (!task.GroupId.HasValue)
//                {
//                    if (task.AssignedTo != userId &&
//                        task.CreatedBy != userId)
//                    {
//                        return Forbid();
//                    }
//                }
//                else
//                {
//                    var member = await _context.GroupMembers
//                        .FirstOrDefaultAsync(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId == userId);

//                    if (member == null)
//                        return Forbid();
//                }

//                var user = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == userId);

//                if (user == null)
//                    return Unauthorized();

//                var userName = $"{user.FirstName} {user.LastName}".Trim();

//                var receiverIds = new List<int>();
//                int? originalTaskIdForForwarder = null;
//                int? forwarderId = null;

//                if (task.GroupId.HasValue)
//                {

//                    receiverIds = await _context.GroupMembers
//                        .Where(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId != null &&
//                            m.UserId != userId)
//                        .Select(m => m.UserId!.Value)
//                        .Distinct()
//                        .ToListAsync();
//                }
//                else
//                {

//                    var forwardedDelivery = await _context.ForwardedTasks
//                        .Where(f =>
//                            f.OriginalTaskId == task.Id &&
//                            f.ForwardedTo == userId)
//                        .OrderByDescending(f => f.ForwardedAt)
//                        .FirstOrDefaultAsync();

//                    if (forwardedDelivery != null)
//                    {
//                        forwarderId = forwardedDelivery.ForwardedBy;

//                        originalTaskIdForForwarder = await _context.ForwardedTasks
//                            .Where(f =>
//                                f.ForwardedBy == forwardedDelivery.ForwardedBy &&
//                                f.ForwardedTo == forwardedDelivery.ForwardedTo &&
//                                f.Id < forwardedDelivery.Id &&
//                                f.OriginalTaskId != task.Id)
//                            .OrderByDescending(f => f.Id)
//                            .Select(f => (int?)f.OriginalTaskId)
//                            .FirstOrDefaultAsync();

//                        if (forwardedDelivery.ForwardedBy != userId)
//                        {
//                            receiverIds.Add(forwardedDelivery.ForwardedBy);
//                        }
//                    }
//                }

//                foreach (var receiverId in receiverIds)
//                {
//                    bool receiverIsForwarder =
//                        forwarderId.HasValue &&
//                        receiverId == forwarderId.Value &&
//                        receiverId != userId;

//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = receiverIsForwarder && originalTaskIdForForwarder.HasValue
//                            ? originalTaskIdForForwarder.Value
//                            : task.Id,
//                        UserId = receiverId,
//                        SenderId = userId,
//                        Type = "TaskIgnored",
//                        Message = $"{userName} ignored the task \"{task.Title}\".",
//                        IsRead = false,
//                        SentAt = AppClock.Now
//                    });
//                }

//                if (!task.GroupId.HasValue)
//                {
//                    task.Status = "Ignored";
//                    task.UpdatedAt = AppClock.Now;
//                }

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task ignored successfully.",
//                    taskId = task.Id,
//                    ignoredBy = userId,
//                    ignoredByName = userName
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    message = "Error while ignoring task.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("{taskId}/mention")]
//        public async Task<IActionResult> MentionUsers(int taskId, [FromBody] MentionUserRequest request)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (!int.TryParse(userIdClaim, out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                if (request == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request is required."
//                    });
//                }

//                var mentionedUserIds = (request.MentionedUserIds ?? new List<int>())
//                    .Where(id => id > 0)
//                    .Distinct()
//                    .ToList();

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == taskId);

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (!task.GroupId.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Only group tasks can contain mentions."
//                    });
//                }

//                int groupId = task.GroupId.Value;

//                bool currentUserIsMember = await _context.GroupMembers
//                    .AnyAsync(m =>
//                        m.GroupId == groupId &&
//                        m.UserId == currentUserId);

//                if (!currentUserIsMember)
//                {
//                    return Forbid();
//                }

//                if (mentionedUserIds.Count == 0)
//                {
//                    var existingMentions = await _context.TaskMentions
//                        .Where(x => x.TaskId == taskId)
//                        .Include(x => x.MentionedUser)
//                        .Include(x => x.MentionedByNavigation)
//                        .Select(x => new
//                        {
//                            id = x.Id,
//                            taskId = x.TaskId,
//                            mentionedUserId = x.MentionedUserId,
//                            mentionedUserName =
//                                ((x.MentionedUser.FirstName ?? "") + " " +
//                                 (x.MentionedUser.LastName ?? "")).Trim(),
//                            mentionedBy = x.MentionedBy,
//                            mentionedAt = x.MentionedAt
//                        })
//                        .OrderByDescending(x => x.mentionedAt)
//                        .ToListAsync();

//                    return Ok(new
//                    {
//                        success = true,
//                        message = "No members were selected for mention.",
//                        data = existingMentions
//                    });
//                }

//                if (mentionedUserIds.Contains(currentUserId))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "You cannot mention yourself."
//                    });
//                }

//                var validGroupMemberIds = await _context.GroupMembers
//                    .Where(m =>
//                        m.GroupId == groupId &&
//                        m.UserId.HasValue &&
//                        mentionedUserIds.Contains(m.UserId.Value))
//                    .Select(m => m.UserId!.Value)
//                    .Distinct()
//                    .ToListAsync();

//                var invalidUserIds = mentionedUserIds
//                    .Except(validGroupMemberIds)
//                    .ToList();

//                if (invalidUserIds.Count > 0)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "One or more selected users are not members of this group.",
//                        invalidUserIds = invalidUserIds
//                    });
//                }

//                var alreadyMentionedUserIds = await _context.TaskMentions
//                    .Where(x =>
//                        x.TaskId == taskId &&
//                        mentionedUserIds.Contains(x.MentionedUserId))
//                    .Select(x => x.MentionedUserId)
//                    .ToListAsync();

//                var newMentionedUserIds = mentionedUserIds
//                    .Except(alreadyMentionedUserIds)
//                    .ToList();

//                var sender = await _context.Users
//                    .FirstOrDefaultAsync(u => u.Id == currentUserId);

//                string senderName =
//                    $"{sender?.FirstName ?? ""} {sender?.LastName ?? ""}".Trim();

//                if (string.IsNullOrWhiteSpace(senderName))
//                {
//                    senderName = "A group member";
//                }

//                string taskTitle = task.Title ?? "a task";

//                var mentionedUsers = await _context.Users
//                    .Where(u => newMentionedUserIds.Contains(u.Id))
//                    .ToListAsync();

//                var newMentions = new List<TaskMention>();
//                var newNotifications = new List<Notification>();

//                foreach (var mentionedUser in mentionedUsers)
//                {
//                    var mention = new TaskMention
//                    {
//                        TaskId = taskId,
//                        MentionedUserId = mentionedUser.Id,
//                        MentionedBy = currentUserId,
//                        MentionedAt = AppClock.Now
//                    };

//                    newMentions.Add(mention);

//                    var notification = new Notification
//                    {
//                        TaskId = taskId,
//                        UserId = mentionedUser.Id,
//                        SenderId = currentUserId,
//                        Type = "Mention",
//                        Message = $"{senderName} mentioned you in task \"{taskTitle}\".",
//                        IsRead = false,
//                        SentAt = AppClock.Now
//                    };

//                    newNotifications.Add(notification);
//                }

//                if (newMentions.Count > 0)
//                {
//                    _context.TaskMentions.AddRange(newMentions);
//                }

//                if (newNotifications.Count > 0)
//                {
//                    _context.Notifications.AddRange(newNotifications);
//                }

//                await _context.SaveChangesAsync();

//                var result = newMentions
//                    .Select(mention =>
//                    {
//                        var user = mentionedUsers
//                            .FirstOrDefault(u => u.Id == mention.MentionedUserId);

//                        return new
//                        {
//                            id = mention.Id,
//                            taskId = mention.TaskId,
//                            mentionedUserId = mention.MentionedUserId,
//                            mentionedUserName =
//                                $"{user?.FirstName ?? ""} {user?.LastName ?? ""}".Trim(),
//                            mentionedBy = mention.MentionedBy,
//                            mentionedAt = mention.MentionedAt
//                        };
//                    })
//                    .ToList();

//                return Ok(new
//                {
//                    success = true,
//                    message = newMentions.Count == 0
//                        ? "All selected members were already mentioned."
//                        : $"{newMentions.Count} member(s) mentioned successfully.",
//                    data = result,
//                    alreadyMentionedUserIds = alreadyMentionedUserIds
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("{taskId}/mentions")]
//        public async Task<IActionResult> GetTaskMentions(int taskId)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (!int.TryParse(userIdClaim, out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(t => t.Id == taskId);

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found."
//                    });
//                }

//                if (!task.GroupId.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "This is not a group task."
//                    });
//                }

//                int groupId = task.GroupId.Value;

//                bool isMember = await _context.GroupMembers
//                    .AnyAsync(m =>
//                        m.GroupId == groupId &&
//                        m.UserId == currentUserId);

//                if (!isMember)
//                {
//                    return Forbid();
//                }

//                var mentions = await _context.TaskMentions
//                    .Where(x => x.TaskId == taskId)
//                    .Include(x => x.MentionedUser)
//                    .Include(x => x.MentionedByNavigation)
//                    .Select(x => new
//                    {
//                        id = x.Id,

//                        taskId = x.TaskId,

//                        mentionedUserId = x.MentionedUserId,

//                        mentionedUserName =
//                            ((x.MentionedUser.FirstName ?? "") + " " +
//                             (x.MentionedUser.LastName ?? "")).Trim(),

//                        mentionedBy = x.MentionedBy,

//                        mentionedByName =
//                            ((x.MentionedByNavigation.FirstName ?? "") + " " +
//                             (x.MentionedByNavigation.LastName ?? "")).Trim(),

//                        mentionedAt = x.MentionedAt
//                    })
//                    .OrderByDescending(x => x.mentionedAt)
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,
//                    count = mentions.Count,
//                    data = mentions
//                });
//            }
//            catch (Exception ex)
//            {
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpGet("group/{groupId}/dashboard")]
//        public async Task<IActionResult> GetGroupDashboard(int groupId)
//        {
//            try
//            {
//                var userIdClaim = User.FindFirst("UserId")?.Value;

//                if (!int.TryParse(userIdClaim, out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        message = "Invalid user authentication."
//                    });
//                }

//                var group = await _context.GroupsUsers
//                    .FirstOrDefaultAsync(g => g.Id == groupId);

//                if (group == null)
//                {
//                    return NotFound(new
//                    {
//                        message = "Group not found."
//                    });
//                }

//                var isMember = await _context.GroupMembers
//                    .AnyAsync(gm =>
//                        gm.GroupId == groupId &&
//                        gm.UserId == currentUserId);

//                var isCreator = group.CreatedBy == currentUserId;

//                if (!isMember && !isCreator)
//                {
//                    return Forbid();
//                }

//                var members = await (
//                    from gm in _context.GroupMembers
//                    join u in _context.Users
//                        on gm.UserId equals u.Id into userJoin
//                    from u in userJoin.DefaultIfEmpty()
//                    where gm.GroupId == groupId
//                    select new
//                    {
//                        id = gm.Id,
//                        userId = gm.UserId,
//                        name = u != null
//                            ? (!string.IsNullOrWhiteSpace(gm.Name)
//                                ? gm.Name
//                                : (u.FirstName + " " + u.LastName).Trim())
//                            : gm.Name,
//                        phone = u != null
//                            ? u.PhoneNumber
//                            : gm.Phone,
//                        role = gm.Role,
//                        isRegistered = gm.UserId != null
//                    }
//                ).ToListAsync();

//                var tasks = await (
//                    from t in _context.Tasks
//                    join creator in _context.Users
//                        on t.CreatedBy equals creator.Id into creatorJoin
//                    from creator in creatorJoin.DefaultIfEmpty()

//                    join assigned in _context.Users
//                        on t.AssignedTo equals assigned.Id into assignedJoin
//                    from assigned in assignedJoin.DefaultIfEmpty()

//                    where t.GroupId == groupId

//                    select new
//                    {
//                        id = t.Id,
//                        title = t.Title,
//                        description = t.Description,
//                        isTimeBased = t.IsTimeBased,

//                        dueDate = t.DueDate,
//                        dueTime = t.DueTime,

//                        groupId = t.GroupId,

//                        createdBy = t.CreatedBy,
//                        createdByName = creator != null
//                            ? (creator.FirstName + " " + creator.LastName).Trim()
//                            : "",

//                        assignedTo = t.AssignedTo,
//                        assignedToName = assigned != null
//                            ? (assigned.FirstName + " " + assigned.LastName).Trim()
//                            : "",

//                        status = t.Status,

//                        latitude = t.Latitude,
//                        longitude = t.Longitude,

//                        geofenceRadiusMeters =
//                            t.GeofenceRadiusMeters,

//                        geofenceEnabled =
//                            t.GeofenceEnabled,

//                        createdAt = t.CreatedAt,
//                        updatedAt = t.UpdatedAt
//                    }
//                )
//                .OrderByDescending(t => t.createdAt)
//                .ToListAsync();

//                var taskIds = tasks
//                    .Select(t => t.id)
//                    .ToList();

//                var mentions = await (
//                    from tm in _context.TaskMentions
//                    join u in _context.Users
//                        on tm.MentionedUserId equals u.Id
//                    where taskIds.Contains(tm.TaskId)
//                    select new
//                    {
//                        taskId = tm.TaskId,
//                        mentionedUserId = tm.MentionedUserId,
//                        mentionedUserName =
//                            (u.FirstName + " " + u.LastName).Trim(),
//                        mentionedAt = tm.MentionedAt
//                    }
//                ).ToListAsync();

//                var activityRows = await (
//                    from n in _context.Notifications
//                    join s in _context.Users
//                        on n.SenderId equals s.Id into senderJoin
//                    from s in senderJoin.DefaultIfEmpty()
//                    where taskIds.Contains(n.TaskId)
//                    orderby n.SentAt descending
//                    select new
//                    {
//                        id = n.Id,
//                        taskId = n.TaskId,
//                        taskTitle = n.Task.Title,
//                        type = n.Type,
//                        message = n.Message,
//                        senderId = n.SenderId,
//                        senderName = s != null
//                            ? (s.FirstName + " " + s.LastName).Trim()
//                            : null,
//                        isRead = n.IsRead,
//                        sentAt = n.SentAt
//                    })
//                    .Take(60)
//                    .ToListAsync();

//                var recentActivity = activityRows
//                    .GroupBy(a => new
//                    {
//                        a.taskId,
//                        a.type,
//                        a.senderId,
//                        a.message
//                    })
//                    .Select(g => g.First())
//                    .OrderByDescending(a => a.sentAt)
//                    .Take(15)
//                    .ToList();

//                var taskResult = tasks.Select(t => new
//                {
//                    t.id,
//                    t.title,
//                    t.description,
//                    t.isTimeBased,
//                    t.dueDate,
//                    t.dueTime,
//                    t.groupId,
//                    t.createdBy,
//                    t.createdByName,
//                    t.assignedTo,
//                    t.assignedToName,
//                    t.status,
//                    t.latitude,
//                    t.longitude,
//                    t.geofenceRadiusMeters,
//                    t.geofenceEnabled,
//                    t.createdAt,
//                    t.updatedAt,

//                    mentions = mentions
//                        .Where(m => m.taskId == t.id)
//                        .Select(m => new
//                        {
//                            m.mentionedUserId,
//                            m.mentionedUserName,
//                            m.mentionedAt
//                        })
//                        .ToList()
//                }).ToList();

//                var pendingCount = taskResult.Count(t =>
//                    !string.Equals(
//                        t.status,
//                        "Done",
//                        StringComparison.OrdinalIgnoreCase));

//                var completedCount = taskResult.Count(t =>
//                    string.Equals(
//                        t.status,
//                        "Done",
//                        StringComparison.OrdinalIgnoreCase));

//                return Ok(new
//                {
//                    groupId = group.Id,
//                    groupName = group.Name,
//                    isCreator = isCreator,
//                    createdBy = group.CreatedBy,

//                    totalMembers = members.Count,

//                    members = members,

//                    totalTasks = taskResult.Count,

//                    pendingTasks = pendingCount,

//                    completedTasks = completedCount,

//                    tasks = taskResult,

//                    recentActivity = recentActivity
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine(
//                    "GetGroupDashboard Error: " +
//                    ex.ToString());

//                return StatusCode(500, new
//                {
//                    message = "Failed to load group dashboard.",
//                    error = "An internal server error occurred."
//                });
//            }
//        }

//        [HttpPost("group/{id}/leave")]
//        public async Task<IActionResult> LeaveGroup(int id)
//        {
//            try
//            {
//                var userId = GetCurrentUserId();
//                if (userId == null)
//                {
//                    return Unauthorized(new { success = false, message = "User is not authenticated." });
//                }

//                var group = await _context.GroupsUsers
//                    .AsNoTracking()
//                    .FirstOrDefaultAsync(g => g.Id == id);

//                if (group == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        code = "GROUP_NOT_FOUND",
//                        message = "Group not found."
//                    });
//                }

//                if (group.CreatedBy == userId.Value)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        code = "CREATOR_CANNOT_LEAVE",
//                        message = "The group creator cannot exit. Delete the group instead."
//                    });
//                }

//                var isMember = await _context.GroupMembers
//                    .AnyAsync(m => m.GroupId == id && m.UserId == userId.Value);

//                if (!isMember)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        code = "NOT_A_MEMBER",
//                        message = "You are not a member of this group."
//                    });
//                }

//                await using var transaction = await _context.Database.BeginTransactionAsync();

//                await _context.Tasks
//                    .Where(t => t.GroupId == id &&
//                                t.AssignedTo == userId.Value &&
//                                t.Status != "Done")
//                    .ExecuteUpdateAsync(s => s
//                        .SetProperty(t => t.AssignedTo, (int?)null)
//                        .SetProperty(t => t.UpdatedAt, AppClock.Now));

//                await _context.GroupMembers
//                    .Where(m => m.GroupId == id && m.UserId == userId.Value)
//                    .ExecuteDeleteAsync();

//                await transaction.CommitAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "You left the group.",
//                    groupId = id
//                });
//            }
//            catch (Exception ex)
//            {
//                Console.WriteLine("LeaveGroup Error: " + ex.Message);
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "Failed to leave group."
//                });
//            }
//        }

//    }

//    public class SnoozeTaskRequest
//    {
//        public int MinutesToSnooze { get; set; }
//    }

//    public class MentionUserRequest
//    {
//        public List<int> MentionedUserIds { get; set; } = new List<int>();
//    }
//}
//>>>>>>> b33a215342458c28bbd01d71ee1413fc82a34541
