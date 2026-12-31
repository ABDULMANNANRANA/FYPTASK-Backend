using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers
{
    // ============================================================
    // GROUP ARRIVAL ALERT  —  location-based GROUP tasks that only
    // alert the creator once every required member has physically
    // turned up.
    //
    // A separate controller rather than more methods on the 2,200-line
    // ManagmentController: this is a self-contained concern with its own
    // validation and its own permission model. It reuses the SAME
    // GroupsUsers / GroupMembers / Tasks / Notifications tables and the
    // same JWT authentication — no parallel entities.
    //
    // REQUIRES (see Models/Task.GroupArrival.cs):
    //   Task.IsGroupArrival, Task.GroupArrivalStatus, Task.DestinationName,
    //   Task.DestinationAddress, Task.ArrivalNotified, Task.ArrivalNotifiedAt
    // and the dbo.TaskRequiredMembers table used by GroupArrivalService.
    //
    // ROUTES (all under /api/GroupArrival)
    //   POST {taskId}/location-update      a required member reports a GPS fix
    //   GET  {taskId}/arrival-status       the arrival screen's data
    //   POST {taskId}/reset-arrival        creator/group member re-arms tracking
    //   POST {taskId}/cancel-arrival       stop tracking without deleting
    //   GET  active                        tasks this user must arrive at
    //
    // Every one of these refuses to work on a task that is not a
    // group-arrival task, so existing tasks are untouched.
    // ============================================================
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class GroupArrivalController(
        TodoSmartAlertsContext db,
        GroupArrivalService arrival,
        ILogger<GroupArrivalController> logger) : ControllerBase
    {
        // ------------------------------------------------------------
        // IDENTITY
        // ------------------------------------------------------------
        private bool TryGetCurrentUserId(out int userId)
        {
            userId = 0;

            var claim = User.FindFirstValue(ClaimTypes.NameIdentifier)
                        ?? User.FindFirstValue("UserId");

            return int.TryParse(claim, out userId);
        }

        private IActionResult NotAuthenticated() =>
            Unauthorized(new { success = false, message = "Invalid or expired token." });

        private IActionResult ArrivalTaskNotFound() =>
            NotFound(new
            {
                success = false,
                message = "Location-based group task not found."
            });

        // ============================================================
        // POST: api/GroupArrival/{taskId}/location-update
        //
        // The client sends WHERE IT IS and nothing else. It cannot send
        // "arrived", and it cannot send "everyone arrived" — both are
        // derived by GroupArrivalService from the coordinates and the
        // stored destination.
        // ============================================================
        [HttpPost("{taskId}/location-update")]
        public async Task<IActionResult> SubmitLocation(
            int taskId,
            [FromBody] LocationUpdateDto? model,
            CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            if (model == null)
            {
                return BadRequest(new { success = false, message = "Request body is required." });
            }

            if (model.Latitude is < -90 or > 90 || model.Longitude is < -180 or > 180)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Latitude must be between -90 and 90, longitude between -180 and 180."
                });
            }

            if (model.AccuracyMeters is < 0 or > 100_000)
            {
                return BadRequest(new { success = false, message = "AccuracyMeters is out of range." });
            }

            if (model.AltitudeMeters is < -500 or > 9_000)
            {
                return BadRequest(new { success = false, message = "AltitudeMeters is out of range." });
            }

            if (model.AltitudeAccuracyMeters is < 0 or > 10_000)
            {
                return BadRequest(new { success = false, message = "AltitudeAccuracyMeters is out of range." });
            }

            var task = await arrival.FindArrivalTaskAsync(taskId, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            // Only a required member may report a position. A group mate who
            // is not on the list cannot move anyone's status, and cannot use
            // this endpoint to learn where the fence is.
            bool isRequired = await arrival.IsRequiredMemberAsync(taskId, userId, cancellationToken);

            if (!isRequired)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    success = false,
                    message = "You are not a required member of this task."
                });
            }

            // Tracking stops when the task is done / cancelled. Returning 409
            // rather than silently accepting tells the app to stop watching.
            if (!GroupArrivalService.IsTrackingActive(task))
            {
                return Conflict(new
                {
                    success = false,
                    code = "TRACKING_STOPPED",
                    message = "Arrival tracking has ended for this task.",
                    data = new
                    {
                        groupArrivalStatus = task.GroupArrivalStatus ?? GroupArrival.Waiting
                    }
                });
            }

            var result = await arrival.RecordLocationAsync(
                taskId, userId,
                model.Latitude, model.Longitude,
                model.AccuracyMeters,
                model.AltitudeMeters,
                model.AltitudeAccuracyMeters,
                cancellationToken);

            // Null also covers "no longer a required member" and "task has no
            // destination" — from the app's point of view the watcher is done
            // either way, so one stop code is enough.
            if (result == null)
            {
                return Conflict(new
                {
                    success = false,
                    code = "TRACKING_STOPPED",
                    message = "Arrival tracking has ended for this task."
                });
            }

            return Ok(new
            {
                success = true,
                message = result.MemberArrived
                    ? "Arrival recorded."
                    : "Location recorded — not yet inside the destination area.",
                data = new
                {
                    memberArrived = result.MemberArrived,
                    distanceMeters = result.DistanceMeters,
                    arrivedCount = result.ArrivedCount,
                    requiredCount = result.RequiredCount,
                    allArrived = result.AllArrived,
                    notificationSent = result.NotificationSent,
                    groupArrivalStatus = result.GroupArrivalStatus,

                    hasBuildingStage = result.HasBuildingStage,
                    hasReachedBuilding = result.HasReachedBuilding,
                    distanceToBuildingMeters = result.DistanceToBuildingMeters,

                    hasDestinationStage = result.HasDestinationStage,
                    hasReachedDestination = result.HasReachedDestination,
                    distanceToDestinationMeters = result.DistanceToDestinationMeters,
                    destinationArrivedCount = result.DestinationArrivedCount,
                    allReachedDestination = result.AllReachedDestination,
                    destinationNotificationSent = result.DestinationNotificationSent,

                    floorKnown = result.FloorKnown,
                    floorEstimate = result.FloorEstimate
                }
            });
        }

        // ============================================================
        // GET: api/GroupArrival/{taskId}/arrival-status
        //
        // Polled by the arrival screen. The app does not decide anything
        // from this — it only renders it.
        // ============================================================
        [HttpGet("{taskId}/arrival-status")]
        public async Task<IActionResult> GetArrivalStatus(
            int taskId,
            CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var task = await arrival.FindArrivalTaskAsync(taskId, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            // Visible to the creator and to the group's live members. An
            // outsider gets the same 404 they would get for a task that does
            // not exist, so ids cannot be probed.
            bool canView = task.CreatedBy == userId ||
                           await arrival.IsRequiredMemberAsync(taskId, userId, cancellationToken);

            if (!canView && task.GroupId != null)
            {
                var nowPkt = AppClock.Now;

                canView = await db.GroupMembers
                    .AsNoTracking()
                    .Where(m => m.GroupId == task.GroupId.Value && m.UserId == userId)
                    .WhereLive(nowPkt)
                    .AnyAsync(cancellationToken);
            }

            if (!canView)
            {
                return ArrivalTaskNotFound();
            }

            var status = await arrival.GetStatusAsync(taskId, userId, cancellationToken);

            // Defensive: FindArrivalTaskAsync already filtered on
            // IsGroupArrival, so this should never happen — but returning an
            // empty 200 with data:null would make the app render a blank
            // screen instead of stopping.
            if (status == null)
            {
                return ArrivalTaskNotFound();
            }

            return Ok(new { success = true, data = status });
        }

        // ============================================================
        // POST: api/GroupArrival/{taskId}/reset-arrival
        //
        // Clears every status and re-arms the alert. Creator only, or a
        // live member of the group — matching the rest of the API.
        // ============================================================
        [HttpPost("{taskId}/reset-arrival")]
        public async Task<IActionResult> ResetArrival(int taskId, CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var task = await arrival.FindArrivalTaskAsync(taskId, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            bool allowed = await arrival.CanManageTaskAsync(taskId, userId, cancellationToken);

            if (!allowed)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    success = false,
                    message = "Only the task creator or a group member can reset arrival tracking."
                });
            }

            bool reset = await arrival.ResetArrivalAsync(taskId, cancellationToken);

            if (!reset)
            {
                return ArrivalTaskNotFound();
            }

            logger.LogInformation("User {UserId} reset arrival tracking for task {TaskId}.", userId, taskId);

            return Ok(new
            {
                success = true,
                message = "Arrival tracking has been reset. Waiting for all members again.",
                data = new { groupArrivalStatus = GroupArrival.Waiting }
            });
        }

        // ============================================================
        // POST: api/GroupArrival/{taskId}/cancel-arrival
        //
        // Stops tracking permanently for this task without deleting it or
        // touching its Status. Members' watchers receive TRACKING_STOPPED
        // on their next update and shut down.
        // ============================================================
        [HttpPost("{taskId}/cancel-arrival")]
        public async Task<IActionResult> CancelArrival(int taskId, CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var task = await db.Tasks
                .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, cancellationToken);

            if (task == null)
            {
                return ArrivalTaskNotFound();
            }

            bool allowed = await arrival.CanManageTaskAsync(taskId, userId, cancellationToken);

            if (!allowed)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    success = false,
                    message = "Only the task creator or a group member can cancel arrival tracking."
                });
            }

            // Idempotent: cancelling an already-cancelled task is a no-op
            // success, so a double tap on the button is harmless.
            if (!string.Equals(task.GroupArrivalStatus, GroupArrival.Cancelled,
                    StringComparison.OrdinalIgnoreCase))
            {
                task.GroupArrivalStatus = GroupArrival.Cancelled;
                task.UpdatedAt = AppClock.Now;

                await db.TaskDemoTrips.Where(d => d.TaskId == taskId)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsRunning, false), cancellationToken);

                await db.SaveChangesAsync(cancellationToken);

                logger.LogInformation(
                    "User {UserId} cancelled arrival tracking for task {TaskId}.", userId, taskId);
            }

            return Ok(new
            {
                success = true,
                message = "Arrival tracking stopped.",
                data = new { groupArrivalStatus = GroupArrival.Cancelled }
            });
        }

        // ============================================================
        // GET: api/GroupArrival/active
        //
        // Every active arrival task this user is required at. The app uses
        // this to start a background watcher without the user having to
        // open each task.
        // ============================================================
        [HttpGet("active")]
        public async Task<IActionResult> GetActiveArrivals(CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return NotAuthenticated();
            }

            var rows = await db.TaskRequiredMembers
                .AsNoTracking()
                .Where(m => m.UserId == userId &&
                            m.Task.IsGroupArrival &&
                            // NULL status means "not cancelled" — a task must
                            // not vanish from this list just because the
                            // status column was never filled in.
                            (m.Task.GroupArrivalStatus == null ||
                             m.Task.GroupArrivalStatus != GroupArrival.Cancelled) &&
                            m.Task.Status != "Done" &&
                            m.Task.Status != "Completed" &&
                            m.Task.Status != "Cancelled" &&
                            m.Task.Status != "Ignored")
                .OrderBy(m => m.Task.DueDate)
                .Select(m => new
                {
                    taskId = m.TaskId,
                    title = m.Task.Title,
                    destinationName = m.Task.DestinationName,
                    latitude = m.Task.Latitude,
                    longitude = m.Task.Longitude,
                    geofenceRadiusMeters = m.Task.GeofenceRadiusMeters,
                    isTimeBased = m.Task.IsTimeBased,
                    dueDate = m.Task.DueDate,
                    dueTime = m.Task.DueTime,
                    hasArrived = m.HasArrived,
                    arrivedAt = m.ArrivedAt,
                    groupArrivalStatus = m.Task.GroupArrivalStatus ?? GroupArrival.Waiting,
                    arrivalNotified = m.Task.ArrivalNotified
                })
                .ToListAsync(cancellationToken);

            return Ok(new { success = true, data = rows });
        }

        // Each required member controls only their own synthetic position.
        // These endpoints never call or update the real GPS arrival service.
        [HttpPost("{taskId}/demo-trip/start")]
        public async Task<IActionResult> StartDemoTrip(int taskId, CancellationToken ct)
        {
            if (!TryGetCurrentUserId(out var userId)) return NotAuthenticated();
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);
            if (task == null) return ArrivalTaskNotFound();
            if (!await db.TaskRequiredMembers.AnyAsync(m => m.TaskId == taskId && m.UserId == userId, ct)) return Forbid();
            if (!GroupArrivalService.IsTrackingActive(task) || task.Latitude == null || task.Longitude == null)
                return Conflict(new { success = false, message = "This arrival task is not active or has no destination." });

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var run = await db.TaskDemoTrips.FirstOrDefaultAsync(d => d.TaskId == taskId, ct);
            if (run?.ArrivalNotified == true)
                return Conflict(new { success = false, message = "This demo cycle is complete. Ask the task creator to reset the demo before starting another cycle." });

            var now = AppClock.Now;
            if (run == null)
            {
                run = new TaskDemoTrip { TaskId = taskId, StartedAt = now };
                db.TaskDemoTrips.Add(run);
            }

            var member = await db.TaskDemoTripMembers
                .FirstOrDefaultAsync(m => m.TaskId == taskId && m.UserId == userId, ct);
            if (member?.HasArrived == true)
                return Ok(new { success = true, message = "You have already arrived in this demo cycle.", data = new { demoMode = true, alreadyArrived = true } });

            if (member == null)
            {
                var ordinal = await db.TaskRequiredMembers.CountAsync(m => m.TaskId == taskId && m.UserId < userId, ct);
                var latOffset = 0.015 + (ordinal * 0.0025);
                var lngOffset = (ordinal % 2 == 0 ? 1 : -1) * (0.012 + (ordinal * 0.001));
                var latitude = (double)task.Latitude.Value + latOffset;
                var longitude = (double)task.Longitude.Value + lngOffset;
                member = new TaskDemoTripMember
                {
                    TaskId = taskId,
                    UserId = userId,
                    Latitude = (decimal)latitude,
                    Longitude = (decimal)longitude,
                    DistanceMeters = GroupArrivalService.HaversineMeters(latitude, longitude, (double)task.Latitude.Value, (double)task.Longitude.Value),
                    UpdatedAt = now
                };
                db.TaskDemoTripMembers.Add(member);
            }

            run.IsRunning = true;
            run.CompletedAt = null;
            member.IsRunning = true;
            member.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { success = true, message = "Your demo trip started. Only your simulated location will move.", data = new { demoMode = true, isRunning = true, stepIntervalMs = 1000 } });
        }

        [HttpPost("{taskId}/demo-trip/advance")]
        public async Task<IActionResult> AdvanceDemoTrip(int taskId, CancellationToken ct)
        {
            if (!TryGetCurrentUserId(out var userId)) return NotAuthenticated();
            var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);
            if (task == null) return ArrivalTaskNotFound();
            if (!GroupArrivalService.IsTrackingActive(task) || task.Latitude == null || task.Longitude == null)
                return Conflict(new { success = false, message = "This arrival task has ended." });
            if (!await db.TaskRequiredMembers.AnyAsync(m => m.TaskId == taskId && m.UserId == userId, ct)) return Forbid();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var run = await db.TaskDemoTrips.FirstOrDefaultAsync(d => d.TaskId == taskId, ct);
            var member = await db.TaskDemoTripMembers.FirstOrDefaultAsync(m => m.TaskId == taskId && m.UserId == userId, ct);
            if (run == null || member == null || !member.IsRunning)
                return Conflict(new { success = false, message = "Start your demo trip first." });
            if (run.ArrivalNotified)
                return Conflict(new { success = false, message = "This demo cycle is complete. Ask the task creator to reset it." });

            var now = AppClock.Now;

            // Stage 1 (monitoring radius) ONLY — ticking stops here. The
            // destination stage is a separate, explicit member action (see
            // ReachDemoDestination below), not something this auto-tick
            // drifts into on its own.
            if (!member.HasArrived)
            {
                var latitude = (double)member.Latitude + (((double)task.Latitude.Value - (double)member.Latitude) * 0.55);
                var longitude = (double)member.Longitude + (((double)task.Longitude.Value - (double)member.Longitude) * 0.55);
                member.Latitude = (decimal)latitude;
                member.Longitude = (decimal)longitude;
                member.DistanceMeters = GroupArrivalService.HaversineMeters(latitude, longitude, (double)task.Latitude.Value, (double)task.Longitude.Value);
                member.UpdatedAt = now;
                if (member.DistanceMeters <= task.GeofenceRadiusMeters)
                {
                    member.HasArrived = true;
                    member.ArrivedAt = now;
                    member.IsRunning = false;
                }
            }

            await db.SaveChangesAsync(ct);
            var requiredCount = await db.TaskRequiredMembers.CountAsync(m => m.TaskId == taskId, ct);
            var arrivedCount = await db.TaskRequiredMembers.CountAsync(
                required => required.TaskId == taskId && db.TaskDemoTripMembers.Any(simulated =>
                    simulated.TaskId == taskId && simulated.UserId == required.UserId && simulated.HasArrived), ct);
            var allArrived = requiredCount > 0 && arrivedCount == requiredCount;
            var notified = false;

            if (allArrived)
            {
                var claimed = await db.TaskDemoTrips.Where(d => d.TaskId == taskId && !d.ArrivalNotified)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.ArrivalNotified, true)
                        .SetProperty(d => d.IsRunning, false).SetProperty(d => d.CompletedAt, now), ct);
                if (claimed == 1)
                {
                    var arrivedMemberNames = await db.TaskRequiredMembers.AsNoTracking()
                        .Where(required => required.TaskId == taskId &&
                            db.TaskDemoTripMembers.Any(simulated =>
                                simulated.TaskId == taskId &&
                                simulated.UserId == required.UserId &&
                                simulated.HasArrived))
                        .Select(required => (required.User.FirstName + " " + required.User.LastName).Trim())
                        .ToListAsync(ct);
                    var arrivedMembers = string.Join(", ", arrivedMemberNames);
                    db.Notifications.Add(new Notification
                    {
                        TaskId = taskId,
                        UserId = task.CreatedBy,
                        Type = "DemoGroupArrived",
                        Message = $"DEMO: {arrivedMembers} have arrived at {task.DestinationName ?? task.Title}. All required members are here — you can now mark the task Done.",
                        IsRead = false,
                        SentAt = AppClock.Now
                    });
                    await db.SaveChangesAsync(ct);
                    notified = true;
                }
            }
            else
            {
                run.IsRunning = await db.TaskDemoTripMembers.AnyAsync(m => m.TaskId == taskId && m.IsRunning, ct);
                await db.SaveChangesAsync(ct);
            }

            await tx.CommitAsync(ct);
            return Ok(new { success = true, data = new { demoMode = true, memberArrived = member.HasArrived, arrivedCount, requiredCount, allArrived, notificationSent = notified } });
        }

        // ============================================================
        // POST: api/GroupArrival/{taskId}/demo-trip/reach-destination
        //
        // The member's own explicit, one-tap confirmation of the
        // destination stage — the demo's equivalent of the real "I'VE
        // REACHED" check-in, reusing the exact same shared business-rule
        // evaluation (EvaluateStages) the real-GPS path uses. Deliberately
        // separate from AdvanceDemoTrip's auto-ticking: the monitoring
        // radius is reached by watching the simulated trip run; the exact
        // destination is reached by the member explicitly saying so, once.
        // ============================================================
        [HttpPost("{taskId}/demo-trip/reach-destination")]
        public async Task<IActionResult> ReachDemoDestination(int taskId, CancellationToken ct)
        {
            if (!TryGetCurrentUserId(out var userId)) return NotAuthenticated();
            var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);
            if (task == null) return ArrivalTaskNotFound();
            if (!GroupArrivalService.IsTrackingActive(task))
                return Conflict(new { success = false, message = "This arrival task has ended." });
            if (task.DestinationLatitude == null || task.DestinationLongitude == null)
                return BadRequest(new { success = false, message = "No destination configured for this task." });
            if (!await db.TaskRequiredMembers.AnyAsync(m => m.TaskId == taskId && m.UserId == userId, ct)) return Forbid();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var run = await db.TaskDemoTrips.FirstOrDefaultAsync(d => d.TaskId == taskId, ct);
            var member = await db.TaskDemoTripMembers.FirstOrDefaultAsync(m => m.TaskId == taskId && m.UserId == userId, ct);
            if (run == null || member == null)
                return Conflict(new { success = false, message = "Start your demo trip first." });
            if (!member.HasArrived)
                return Conflict(new { success = false, message = "Reach the monitoring radius first — tap Demo Trip above." });

            var now = AppClock.Now;

            if (!member.HasReachedDestination)
            {
                double latitude = (double)task.DestinationLatitude.Value;
                double longitude = (double)task.DestinationLongitude.Value;

                member.Latitude = (decimal)latitude;
                member.Longitude = (decimal)longitude;
                if (task.Latitude.HasValue && task.Longitude.HasValue)
                {
                    member.DistanceMeters = GroupArrivalService.HaversineMeters(latitude, longitude, (double)task.Latitude.Value, (double)task.Longitude.Value);
                }
                member.UpdatedAt = now;

                // One explicit tap IS the member's deliberate confirmation —
                // feed EvaluateStages a consecutive count already one short
                // of the threshold so this single call tips it over, via the
                // exact same shared business rule the real-GPS path uses.
                var stageEvaluation = GroupArrivalService.EvaluateStages(
                    task, latitude, longitude, accuracyMeters: 0, altitudeMeters: null, altitudeAccuracyMeters: null,
                    member.HasReachedBuilding, member.HasReachedDestination,
                    Math.Max(member.DestinationConsecutiveInsideCount, GroupArrival.DestinationConsecutiveReadingsRequired - 1));

                member.HasReachedBuilding = stageEvaluation.HasReachedBuilding;
                if (stageEvaluation.BuildingJustReached)
                {
                    member.BuildingReachedAt = now;
                }
                member.HasReachedDestination = stageEvaluation.HasReachedDestination;
                if (stageEvaluation.DestinationJustReached)
                {
                    member.DestinationArrivedAt = now;
                }
                member.DestinationConsecutiveInsideCount = stageEvaluation.DestinationConsecutiveInsideCount;

                await db.SaveChangesAsync(ct);
            }

            var requiredCount = await db.TaskRequiredMembers.CountAsync(m => m.TaskId == taskId, ct);
            var destinationArrivedCount = await db.TaskRequiredMembers.CountAsync(
                required => required.TaskId == taskId && db.TaskDemoTripMembers.Any(simulated =>
                    simulated.TaskId == taskId && simulated.UserId == required.UserId && simulated.HasReachedDestination), ct);
            var allReachedDestination = requiredCount > 0 && destinationArrivedCount == requiredCount;
            var destinationNotified = false;

            if (allReachedDestination)
            {
                var destinationClaimed = await db.TaskDemoTrips.Where(d => d.TaskId == taskId && !d.DestinationArrivalNotified)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.DestinationArrivalNotified, true), ct);
                if (destinationClaimed == 1)
                {
                    var reachedMemberNames = await db.TaskRequiredMembers.AsNoTracking()
                        .Where(required => required.TaskId == taskId &&
                            db.TaskDemoTripMembers.Any(simulated =>
                                simulated.TaskId == taskId &&
                                simulated.UserId == required.UserId &&
                                simulated.HasReachedDestination))
                        .Select(required => (required.User.FirstName + " " + required.User.LastName).Trim())
                        .ToListAsync(ct);
                    var reachedMembers = string.Join(", ", reachedMemberNames);
                    db.Notifications.Add(new Notification
                    {
                        TaskId = taskId,
                        UserId = task.CreatedBy,
                        Type = "DemoGroupDestinationArrived",
                        Message = $"DEMO: {reachedMembers} have reached the exact destination at {task.DestinationName ?? task.Title}.",
                        IsRead = false,
                        SentAt = AppClock.Now
                    });
                    await db.SaveChangesAsync(ct);
                    destinationNotified = true;
                }
            }

            await tx.CommitAsync(ct);
            return Ok(new
            {
                success = true,
                data = new
                {
                    demoMode = true,
                    memberHasReachedBuilding = member.HasReachedBuilding,
                    memberHasReachedDestination = member.HasReachedDestination,
                    destinationArrivedCount,
                    requiredCount,
                    allReachedDestination,
                    destinationNotificationSent = destinationNotified
                }
            });
        }

        [HttpPost("{taskId}/demo-trip/stop")]
        public async Task<IActionResult> StopDemoTrip(int taskId, CancellationToken ct)
        {
            if (!TryGetCurrentUserId(out var userId)) return NotAuthenticated();
            var taskExists = await db.Tasks.AnyAsync(t => t.Id == taskId && t.IsGroupArrival, ct);
            if (!taskExists) return ArrivalTaskNotFound();
            if (!await db.TaskRequiredMembers.AnyAsync(m => m.TaskId == taskId && m.UserId == userId, ct)) return Forbid();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var run = await db.TaskDemoTrips.FirstOrDefaultAsync(d => d.TaskId == taskId, ct);
            var member = await db.TaskDemoTripMembers.FirstOrDefaultAsync(m => m.TaskId == taskId && m.UserId == userId, ct);
            if (run == null || member == null)
                return Ok(new { success = true, data = new { demoMode = true, isRunning = false } });
            member.IsRunning = false;
            await db.SaveChangesAsync(ct);
            run.IsRunning = await db.TaskDemoTripMembers.AnyAsync(m => m.TaskId == taskId && m.IsRunning, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { success = true, data = new { demoMode = true, isRunning = false } });
        }

        // The creator starts a fresh isolated demo cycle. Real GPS arrival
        // rows and the real task notification latch are never touched.
        [HttpPost("{taskId}/demo-trip/reset")]
        public async Task<IActionResult> ResetDemoTrip(int taskId, CancellationToken ct)
        {
            if (!TryGetCurrentUserId(out var userId)) return NotAuthenticated();
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);
            if (task == null) return ArrivalTaskNotFound();
            if (task.CreatedBy != userId) return Forbid();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.TaskDemoTripMembers.Where(m => m.TaskId == taskId).ExecuteDeleteAsync(ct);
            var run = await db.TaskDemoTrips.FirstOrDefaultAsync(d => d.TaskId == taskId, ct);
            if (run != null)
            {
                run.IsRunning = false;
                run.ArrivalNotified = false;
                run.DestinationArrivalNotified = false;
                run.StartedAt = AppClock.Now;
                run.CompletedAt = null;
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Ok(new { success = true, data = new { demoMode = true, isRunning = false, reset = true } });
        }
    }

    // ############################################################
    // ##  DTOs                                                   ##
    // ############################################################

    /// <summary>
    /// Body for POST api/GroupArrival/{taskId}/location-update.
    ///
    /// Deliberately minimal: position and accuracy ONLY.
    ///
    /// There is no `hasArrived` field and no `allArrived` field, and that is
    /// the point — a client cannot assert either of those. If one were added
    /// here "for convenience", every rule about server-side verification
    /// would collapse into trust in the app.
    ///
    /// No [Required] attributes: Lat/Long are non-nullable doubles, so a
    /// missing value arrives as 0/0 (a valid coordinate, far from most
    /// destinations). Range validation lives in the action so the error
    /// shape stays consistent with the rest of the API.
    /// </summary>
    public class LocationUpdateDto
    {
        public double Latitude { get; set; }

        public double Longitude { get; set; }

        /// <summary>Horizontal accuracy in metres, as reported by the OS.</summary>
        public double? AccuracyMeters { get; set; }

        /// <summary>
        /// Altitude in metres, if the device/library provided one. Optional —
        /// an older client (or a device with no altitude fix) sends neither
        /// this nor AltitudeAccuracyMeters, and floor estimation simply
        /// degrades to "Floor Unknown" server-side.
        /// </summary>
        public double? AltitudeMeters { get; set; }

        public double? AltitudeAccuracyMeters { get; set; }
    }
}
