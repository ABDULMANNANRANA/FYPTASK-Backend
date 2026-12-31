using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers;

// ============================================================
// TASK RELIABILITY ANALYSIS (rule-based — see TaskReliabilityService
// for the full design notes on what counts as evidence and why).
//
// Exposed as ONE read-only endpoint, consulted by the app right
// before a creator finalises a personal assignment, a forward, or
// picks required members for a group-arrival task. It never blocks,
// changes or creates anything — purely informational.
//
// PRIVACY (spec, verbatim: "a task creator must not receive access
// to private task descriptions or unrelated personal information
// belonging to another user"): the response carries only aggregate
// counts and a category/recommendation string — never a task title,
// description, or any other task content. Authorization additionally
// requires the caller to already be allowed to see this user as a
// possible assignee at all (an accepted contact, or a shared group) —
// the same population the recipient dropdown and required-members
// checklist already draw from, so this endpoint exposes nothing a
// creator could not already reach by starting that assignment.
// ============================================================
[Authorize]
[Route("api/[controller]")]
[ApiController]
public class TaskReliabilityController : ControllerBase
{
    private readonly TodoSmartAlertsContext _context;
    private readonly TaskReliabilityService _reliability;

    public TaskReliabilityController(TodoSmartAlertsContext context, TaskReliabilityService reliability)
    {
        _context = context;
        _reliability = reliability;
    }

    private bool TryGetCurrentUserId(out int userId)
    {
        userId = 0;
        var claim = User.FindFirst("UserId")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return int.TryParse(claim, out userId) && userId > 0;
    }

    /// <summary>
    /// Is <paramref name="requesterId"/> allowed to see a reliability summary
    /// for <paramref name="targetUserId"/>? True for: themself, an accepted
    /// contact either direction, or any shared group membership (live or
    /// not — group history is enough to justify the check; this mirrors who
    /// could already appear in the recipient dropdown or a required-members
    /// checklist for that requester).
    /// </summary>
    private async Task<bool> CanViewAsync(int requesterId, int targetUserId, CancellationToken ct)
    {
        if (requesterId == targetUserId) return true;

        var lower = Math.Min(requesterId, targetUserId);
        var upper = Math.Max(requesterId, targetUserId);

        var isContact = await _context.ContactRequests.AsNoTracking()
            .AnyAsync(r => r.LowerUserId == lower && r.UpperUserId == upper && r.Status == "Accepted", ct);
        if (isContact) return true;

        var requesterGroupIds = _context.GroupMembers.AsNoTracking()
            .Where(m => m.UserId == requesterId)
            .Select(m => m.GroupId);

        var sharesGroup = await _context.GroupMembers.AsNoTracking()
            .AnyAsync(m => m.UserId == targetUserId && requesterGroupIds.Contains(m.GroupId), ct);

        return sharesGroup;
    }

    // --------------------------------------------------------
    // GET api/TaskReliability/user/{userId}
    // --------------------------------------------------------
    [HttpGet("user/{userId:int}")]
    public async Task<IActionResult> GetUserReliability(int userId, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var requesterId))
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var targetExists = await _context.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive == true, ct);
        if (!targetExists)
        {
            return NotFound(new { success = false, message = "User not found." });
        }

        if (!await CanViewAsync(requesterId, userId, ct))
        {
            return Forbid();
        }

        var result = await _reliability.ComputeAsync(_context, userId, ct);

        return Ok(new
        {
            success = true,
            message = "Reliability summary computed.",
            data = new
            {
                userId = result.UserId,
                totalEligibleTasks = result.TotalEligibleTasks,
                completedTasks = result.CompletedTasks,
                rejectedTasks = result.RejectedTasks,
                ignoredTasks = result.IgnoredTasks,
                expiredTasks = result.ExpiredTasks,
                completionRate = result.CompletionRate,
                reliabilityCategory = result.ReliabilityCategory,
                recommendation = result.Recommendation
            }
        });
    }
}
