using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers;

// ============================================================
// NEAREST-MEMBER TASK ASSIGNMENT (Feature 8)
// ------------------------------------------------------------
// Routes live under api/Task, next to TaskController, following
// the existing convention of sharing a prefix (TaskDependencies-
// Controller already shares api/Task; ContactsController shares
// api/User the same way). No existing endpoint is duplicated or
// replaced.
//
// ENDPOINTS (spec §10)
//   POST  api/Task/{taskId}/assign-nearest                     start
//   GET   api/Task/assignment-requests                         my offers
//   POST  api/Task/assignment-requests/{id}/accept             accept
//   POST  api/Task/assignment-requests/{id}/decline            decline
//   GET   api/Task/{taskId}/assignment-status                  status
//   POST  api/Task/{taskId}/restart-assignment                 restart
//
// Every action identifies the caller from the JWT "UserId" claim
// (never from a body field — spec §13), validates group membership
// and the offer recipient, and returns the { success, message, data }
// shape the rest of this API uses.
// ============================================================
[Authorize]
[Route("api/Task")]
[ApiController]
public class TaskAssignmentController : ControllerBase
{
    private readonly TodoSmartAlertsContext _context;
    private readonly TaskAssignmentService _assignment;

    public TaskAssignmentController(TodoSmartAlertsContext context, TaskAssignmentService assignment)
    {
        _context = context;
        _assignment = assignment;
    }

    // --------------------------------------------------------
    // POST api/Task/{taskId}/assign-nearest
    // Starts the sequential nearest-member assignment for an
    // existing unassigned group location task.
    // --------------------------------------------------------
    [HttpPost("{taskId:int}/assign-nearest")]
    public async Task<IActionResult> StartAssignment(int taskId, [FromBody] StartAssignmentDto? body)
    {
        try
        {
            if (!TryGetUserId(out int userId))
            {
                return Unauthorized(new { success = false, message = "Invalid or expired token." });
            }

            var result = await _assignment.StartForExistingTaskAsync(
                _context, taskId, userId,
                body?.ResponseTimeoutMinutes,
                body?.RetryDeclined ?? false,
                isRestart: false);

            if (!result.Started && result.Process == null)
            {
                return BadRequest(new { success = false, message = result.Message });
            }

            return Ok(new
            {
                success = result.Started,
                message = result.Message,
                data = ToStartData(result)
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"StartAssignment Error: {ex.Message}");
            return StatusCode(500, new { success = false, message = "Failed to start nearest-member assignment." });
        }
    }

    // --------------------------------------------------------
    // POST api/Task/{taskId}/restart-assignment
    // Cancels any active process and starts a fresh one.
    // --------------------------------------------------------
    [HttpPost("{taskId:int}/restart-assignment")]
    public async Task<IActionResult> RestartAssignment(int taskId, [FromBody] RestartAssignmentDto? body)
    {
        try
        {
            if (!TryGetUserId(out int userId))
            {
                return Unauthorized(new { success = false, message = "Invalid or expired token." });
            }

            var result = await _assignment.StartForExistingTaskAsync(
                _context, taskId, userId,
                body?.ResponseTimeoutMinutes,
                body?.RetryDeclined ?? false,
                isRestart: true);

            if (!result.Started && result.Process == null)
            {
                return BadRequest(new { success = false, message = result.Message });
            }

            return Ok(new
            {
                success = result.Started,
                message = result.Message,
                data = ToStartData(result)
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"RestartAssignment Error: {ex.Message}");
            return StatusCode(500, new { success = false, message = "Failed to restart nearest-member assignment." });
        }
    }

    // --------------------------------------------------------
    // GET api/Task/assignment-requests?activeOnly=true
    // The logged-in member's OWN offers. Nobody else's requests
    // are ever included (spec §4 privacy).
    // --------------------------------------------------------
    [HttpGet("assignment-requests")]
    public async Task<IActionResult> GetMyRequests([FromQuery] bool activeOnly = false)
    {
        try
        {
            if (!TryGetUserId(out int userId))
            {
                return Unauthorized(new { success = false, message = "Invalid or expired token." });
            }

            var requests = await _assignment.GetMyRequestsAsync(_context, userId, activeOnly);

            return Ok(new
            {
                success = true,
                message = "Assignment requests loaded.",
                data = requests
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GetMyRequests Error: {ex.Message}");
            return StatusCode(500, new { success = false, message = "Failed to load assignment requests." });
        }
    }

    // --------------------------------------------------------
    // POST api/Task/assignment-requests/{requestId}/accept
    // Only the currently selected recipient can accept, only
    // before the deadline, only once (spec §12.3/§12.4/§12.18).
    // --------------------------------------------------------
    [HttpPost("assignment-requests/{requestId:int}/accept")]
    public async Task<IActionResult> Accept(int requestId)
    {
        try
        {
            if (!TryGetUserId(out int userId))
            {
                return Unauthorized(new { success = false, message = "Invalid or expired token." });
            }

            var result = await _assignment.AcceptAsync(_context, requestId, userId);

            if (!result.Success)
            {
                return Conflict(new
                {
                    success = false,
                    message = result.Message,
                    data = result.Request == null ? null : new { requestId = result.Request.Id, requestStatus = result.Request.RequestStatus, processStatus = result.Process?.ProcessStatus }
                });
            }

            return Ok(new
            {
                success = true,
                message = result.Message,
                data = new
                {
                    requestId = result.Request!.Id,
                    requestStatus = result.Request.RequestStatus,
                    processStatus = result.Process!.ProcessStatus,
                    taskId = result.Request.TaskId
                }
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Accept Error: {ex.Message}");
            return StatusCode(500, new { success = false, message = "Failed to accept the assignment." });
        }
    }

    // --------------------------------------------------------
    // POST api/Task/assignment-requests/{requestId}/decline
    // Records the decline and advances to the next nearest member.
    // --------------------------------------------------------
    [HttpPost("assignment-requests/{requestId:int}/decline")]
    public async Task<IActionResult> Decline(int requestId)
    {
        try
        {
            if (!TryGetUserId(out int userId))
            {
                return Unauthorized(new { success = false, message = "Invalid or expired token." });
            }

            var result = await _assignment.DeclineAsync(_context, requestId, userId);

            if (!result.Success)
            {
                return Conflict(new { success = false, message = result.Message });
            }

            return Ok(new
            {
                success = true,
                message = result.Message,
                data = new
                {
                    requestId = result.Request!.Id,
                    requestStatus = result.Request.RequestStatus,
                    processStatus = result.Process!.ProcessStatus,
                    taskId = result.Request.TaskId
                }
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Decline Error: {ex.Message}");
            return StatusCode(500, new { success = false, message = "Failed to decline the assignment." });
        }
    }

    // --------------------------------------------------------
    // GET api/Task/{taskId}/assignment-status
    // Full process + offer history for the creator/admin; the
    // current recipient sees their own offer; other members see
    // only the coarse status (spec §4.8).
    // --------------------------------------------------------
    [HttpGet("{taskId:int}/assignment-status")]
    public async Task<IActionResult> GetStatus(int taskId)
    {
        try
        {
            if (!TryGetUserId(out int userId))
            {
                return Unauthorized(new { success = false, message = "Invalid or expired token." });
            }

            var (found, allowed, status) = await _assignment.GetStatusAsync(_context, taskId, userId);

            if (!found)
            {
                return NotFound(new { success = false, message = "Task not found." });
            }

            if (!allowed)
            {
                return Ok(new { success = true, message = "Assignment status (limited).", data = status });
            }

            return Ok(new { success = true, message = "Assignment status loaded.", data = status });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GetStatus Error: {ex.Message}");
            return StatusCode(500, new { success = false, message = "Failed to load assignment status." });
        }
    }

    private static object ToStartData(TaskAssignmentService.AssignmentStartResult result) => new
    {
        started = result.Started,
        processId = result.Process?.Id,
        processStatus = result.Process?.ProcessStatus,
        currentRequest = result.CurrentRequest == null ? null : new
        {
            requestId = result.CurrentRequest.Id,
            recipientUserId = result.CurrentRequest.OfferedToUserId,
            recipientName = result.CurrentRecipient?.Name,
            distanceInMeters = result.CurrentRequest.DistanceInMeters,
            isSimulatedLocation = result.CurrentRequest.IsSimulatedLocation,
            responseDeadline = result.CurrentRequest.ResponseDeadline
        }
    };

    private bool TryGetUserId(out int userId)
    {
        userId = 0;
        var claim = User.FindFirst("UserId")?.Value;
        return int.TryParse(claim, out userId) && userId > 0;
    }
}

public class StartAssignmentDto
{
    /// <summary>Optional per-process response window override (minutes). Clamped server-side.</summary>
    public int? ResponseTimeoutMinutes { get; set; }

    /// <summary>Allow contacting members who declined/timed out earlier (spec §8).</summary>
    public bool RetryDeclined { get; set; }
}

public class RestartAssignmentDto
{
    public int? ResponseTimeoutMinutes { get; set; }
    public bool RetryDeclined { get; set; }
}