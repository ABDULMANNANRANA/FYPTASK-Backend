using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers
{
    // ============================================================
    // LOCATION REMINDER (place-based alarm) API
    //
    // Backend for the app's Location Reminder Alarm screen — the
    // screen shown when the phone comes within the geofence radius
    // of a Location Based task's saved place.
    //
    // A Location Based task is one that carries a saved place:
    //   Latitude + Longitude present on the Tasks row.
    // It can be EITHER schedule flavour:
    //   * Location + Time based     (IsTimeBased = true, DueDate + DueTime set)
    //   * Location + Non time based (IsTimeBased = false, DueDate only)
    // and this API serves both identically — the alarm payload always
    // includes the schedule block so the screen can render whichever
    // flavour the task is.
    //
    // Endpoints (all require a JWT):
    //   GET  api/LocationReminder/{id}
    //        Full alarm payload for one location task.
    //
    //   POST api/LocationReminder/{id}/arrived
    //        Body: { latitude, longitude, distanceMeters }
    //        Called by the phone when the geofence fires. Logs a
    //        GeofenceArrival notification (deduped) and returns the
    //        alarm payload.
    //
    //   POST api/LocationReminder/{id}/snooze
    //        Body: { minutesToSnooze, mode }
    //        mode = "timer"   -> remind again in N minutes
    //               (SnoozeLog row, same table the time snooze uses)
    //        mode = "reenter" -> remind on the NEXT arrival at the
    //               place (client re-arms its geofence; no task data
    //               is moved, mirroring the fixed time-snooze which
    //               never touches the task's schedule).
    // ============================================================
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class LocationReminderController : ControllerBase
    {
        private readonly TodoSmartAlertsContext _context;

        public LocationReminderController(TodoSmartAlertsContext context)
        {
            _context = context;
        }

        // ============================================================
        // GET CURRENT USER ID
        // ============================================================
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

        // ============================================================
        // LOAD a location task the user may raise reminders for.
        //
        // Same ownership rule as GET api/Task/geofences and
        // POST api/Task/{id}/done: the task must be assigned to the
        // user (or created by the user when it is a self task).
        // ============================================================
        private async Task<Models.Task?> LoadPlaceTaskAsync(
            int id,
            int userId)
        {
            return await _context.Tasks
                .AsNoTracking()
                .Include(t => t.Group)
                .Include(t => t.CreatedByNavigation)
                .Include(t => t.AssignedToNavigation)
                .FirstOrDefaultAsync(t =>
                    t.Id == id &&
                    (
                        t.AssignedTo == userId ||
                        (
                            t.AssignedTo == null &&
                            t.CreatedBy == userId
                        )
                    ));
        }

        // ============================================================
        // SHARED: build the alarm payload the mobile screen renders.
        //
        // Carries BOTH schedule flavours:
        //   isTimeBased = true  -> dueDate + dueTime describe when
        //   isTimeBased = false -> dueDate only ("anytime that day")
        // and the saved place block for the map.
        // ============================================================
        private object BuildAlarmPayload(Models.Task task)
        {
            // The same normalization GetTaskById uses: a row flagged
            // time-based without a DueTime is really a date-only task.
            bool isTimeBased =
                task.IsTimeBased &&
                task.DueTime.HasValue;

            return new
            {
                id = task.Id,
                title = task.Title,
                description = task.Description,

                isTimeBased = isTimeBased,
                isLocationBased =
                    task.Latitude != null &&
                    task.Longitude != null,

                isCompleted =
                    string.Equals(
                        task.Status,
                        "Done",
                        StringComparison.OrdinalIgnoreCase),

                status = task.Status,

                dueDate = task.DueDate,
                dueTime = task.DueTime,

                // Saved place — the map on the alarm screen.
                latitude = task.Latitude,
                longitude = task.Longitude,
                geofenceRadiusMeters = task.GeofenceRadiusMeters,
                geofenceEnabled = task.GeofenceEnabled,

                groupId = task.GroupId,
                groupName = task.Group != null ? task.Group.Name : null,

                createdBy = task.CreatedBy,
                createdByName =
                    task.CreatedByNavigation != null
                        ? ((task.CreatedByNavigation.FirstName ?? "") + " " +
                           (task.CreatedByNavigation.LastName ?? "")).Trim()
                        : null,

                assignedTo = task.AssignedTo,
                assignedToName =
                    task.AssignedToNavigation != null
                        ? ((task.AssignedToNavigation.FirstName ?? "") + " " +
                           (task.AssignedToNavigation.LastName ?? "")).Trim()
                        : null,

                createdAt = task.CreatedAt,
                updatedAt = task.UpdatedAt
            };
        }

        // ============================================================
        // GET: api/LocationReminder/{id}
        //
        // The alarm payload for one location task. The Location
        // Reminder Alarm screen calls this on mount to refresh the
        // task (it may have been completed or edited since the
        // geofence fired) and to pick up the creator's name etc.
        // ============================================================
        [HttpGet("{id}")]
        public async Task<IActionResult> GetLocationReminder(int id)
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

                var task = await LoadPlaceTaskAsync(id, userId.Value);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool hasPlace =
                    task.Latitude != null &&
                    task.Longitude != null;

                if (!hasPlace)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This task has no saved place."
                    });
                }

                return Ok(new
                {
                    success = true,
                    message = "Location reminder loaded successfully.",
                    data = BuildAlarmPayload(task)
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetLocationReminder Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to load the location reminder."
                });
            }
        }

        // ============================================================
        // POST: api/LocationReminder/{id}/arrived
        //
        // Called by the phone the moment the geofence fires — the
        // user has come within GeofenceRadiusMeters of the saved
        // place and the Location Reminder Alarm screen is opening.
        //
        //   * Validates the task still qualifies (place saved,
        //     geofence enabled, not Done/Cancelled).
        //   * Writes a GeofenceArrival notification so the arrival
        //     shows in the Notification inbox like every reminder.
        //     Duplicate arrivals inside 5 minutes collapse into one
        //     notification (standing on the boundary, GPS jitter...).
        //   * Returns the alarm payload + the reported arrival info.
        // ============================================================
        [HttpPost("{id}/arrived")]
        public async Task<IActionResult> ReportArrival(
            int id,
            [FromBody] LocationArrivalRequest request)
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

                var task = await LoadPlaceTaskAsync(id, userId.Value);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool hasPlace =
                    task.Latitude != null &&
                    task.Longitude != null;

                if (!hasPlace)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This task has no saved place."
                    });
                }

                if (task.Status == "Done" || task.Status == "Cancelled")
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This task is already closed."
                    });
                }

                if (!task.GeofenceEnabled)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "The place reminder for this task is turned off."
                    });
                }

                // =====================================================
                // NOTIFICATION: one GeofenceArrival per task per user,
                // deduped over a 5 minute window so GPS jitter at the
                // boundary cannot flood the inbox.
                // =====================================================
                DateTime windowStart = AppClock.Now.AddMinutes(-5);

                bool recentArrivalLogged =
                    await _context.Notifications.AnyAsync(n =>
                        n.TaskId == task.Id &&
                        n.UserId == userId.Value &&
                        n.Type == "GeofenceArrival" &&
                        n.SentAt >= windowStart);

                if (!recentArrivalLogged)
                {
                    string placeDistance =
                        request.DistanceMeters is >= 0 and < 1000
                            ? $"{Math.Round(request.DistanceMeters.Value)} m"
                            : request.DistanceMeters.HasValue
                                ? $"{(request.DistanceMeters.Value / 1000):0.0} km"
                                : "nearby";

                    _context.Notifications.Add(new Notification
                    {
                        TaskId = task.Id,
                        UserId = userId.Value,
                        SenderId = userId.Value,
                        Type = "GeofenceArrival",
                        Message =
                            $"You arrived {placeDistance} from the place saved for " +
                            $"\"{task.Title}\".",
                        IsRead = false,
                        SentAt = AppClock.Now
                    });

                    await _context.SaveChangesAsync();
                }

                return Ok(new
                {
                    success = true,
                    message = "Arrival recorded.",
                    data = new
                    {
                        // Alarm payload + arrival echo.
                        alarm = BuildAlarmPayload(task),
                        arrival = new
                        {
                            latitude = request.Latitude,
                            longitude = request.Longitude,
                            distanceMeters = request.DistanceMeters,
                            arrivedAt = AppClock.Now
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("ReportArrival Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to record the arrival."
                });
            }
        }

        // ============================================================
        // POST: api/LocationReminder/{id}/snooze
        //
        // Snoozes the LOCATION reminder only. As with the fixed
        // time-snooze, the task's own due date/time and status are
        // NEVER changed — nothing about the task moves.
        //
        //   mode = "timer"   (default)
        //       { minutesToSnooze } -> remind again in N minutes
        //       wherever the user is. Logs a SnoozeLog row (the same
        //       table the time reminder snooze uses) and returns the
        //       wake time.
        //
        //   mode = "reenter"
        //       "Next time I arrive." The phone re-arms its geofence
        //       and only alerts on the NEXT entry into the radius.
        //       Nothing to schedule server-side, so no row is written.
        // ============================================================
        [HttpPost("{id}/snooze")]
        public async Task<IActionResult> SnoozeLocationReminder(
            int id,
            [FromBody] LocationSnoozeRequest request)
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

                string mode =
                    string.IsNullOrWhiteSpace(request.Mode)
                        ? "timer"
                        : request.Mode.Trim().ToLowerInvariant();

                if (mode != "timer" && mode != "reenter")
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Mode must be \"timer\" or \"reenter\"."
                    });
                }

                var task = await LoadPlaceTaskAsync(id, userId.Value);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                bool hasPlace =
                    task.Latitude != null &&
                    task.Longitude != null;

                if (!hasPlace)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This task has no saved place."
                    });
                }

                if (task.Status == "Done" || task.Status == "Cancelled")
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Completed task cannot be snoozed."
                    });
                }

                if (mode == "reenter")
                {
                    // Purely a client-side re-arm: the phone stops
                    // alerting for this visit and alerts on the next
                    // geofence entry. Acknowledge without touching the
                    // task or the snooze log.
                    return Ok(new
                    {
                        success = true,
                        message = "Reminder re-armed for your next arrival.",
                        taskId = task.Id,
                        mode = "reenter",
                        wakeAt = (DateTime?)null
                    });
                }

                // ---- mode == "timer" ----
                // Same bounded range the app offers / the time snooze
                // accepts (5-60 in the UI, up to a day allowed).
                if (request.MinutesToSnooze < 1 ||
                    request.MinutesToSnooze > 1440)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "MinutesToSnooze must be between 1 and 1440."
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

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message =
                        $"Place reminder snoozed for {request.MinutesToSnooze} minutes.",
                    taskId = task.Id,
                    mode = "timer",
                    wakeAt = wakeTime,
                    dueDate = task.DueDate,
                    dueTime = task.DueTime,
                    status = task.Status
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("SnoozeLocationReminder Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to snooze the place reminder."
                });
            }
        }
    }

    // ============================================================
    // REQUEST DTOs
    // ============================================================
    public class LocationArrivalRequest
    {
        /// <summary>Where the phone was when the geofence fired.</summary>
        public decimal? Latitude { get; set; }

        public decimal? Longitude { get; set; }

        /// <summary>Distance to the saved place, in metres (optional).</summary>
        public double? DistanceMeters { get; set; }
    }

    public class LocationSnoozeRequest
    {
        /// <summary>Minutes until the next reminder (mode = "timer").</summary>
        public int MinutesToSnooze { get; set; }

        /// <summary>"timer" (again in N minutes) or "reenter" (next arrival).</summary>
        public string? Mode { get; set; }
    }
}
