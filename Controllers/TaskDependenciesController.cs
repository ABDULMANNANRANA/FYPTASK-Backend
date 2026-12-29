using System.ComponentModel.DataAnnotations;
using System.Data;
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
/// TASK DEPENDENCIES (Task 4)
/// ============================================================
///
/// Routes live under api/Task, next to TaskController, following
/// the existing convention of sharing a prefix (ContactsController
/// shares api/User with UserController the same way). One common
/// implementation serves Personal Tasks and Group Tasks:
///
///   POST   /api/Task/{taskId}/dependencies
///          { "dependsOnTaskIds": [5, 6] }   — add prerequisites
///   GET    /api/Task/{taskId}/dependencies  — full dependency info
///   PUT    /api/Task/{taskId}/dependencies
///          { "dependsOnTaskIds": [5, 8] }   — replace all (validate first)
///   DELETE /api/Task/dependencies/{dependencyId}
///   GET    /api/Task/dependency-candidates?groupId=&excludeTaskId=
///          — eligible prerequisites for the pickers (same scope)
///
/// Every rule (ownership / live group membership, same personal
/// list or same group, no self-dependency, no duplicates, no
/// cycles) is enforced HERE on the server via
/// TaskDependencyService — the frontend picker is only a
/// convenience. Mutations run in a Serializable transaction and
/// re-validate inside it, so two concurrent updates cannot race
/// a circular dependency past the check.
///
/// "Blocked" is never stored: responses carry the calculated
/// isBlocked / blockedReason / incompleteDependencies, and
/// TaskController.MarkDone rejects completing a blocked task.
/// ============================================================
[ApiController]
[Route("api/Task")]
[Authorize]
public class TaskDependenciesController(
    TodoSmartAlertsContext context,
    TaskDependencyService dependencies) : ControllerBase
{
    private int? CurrentUserId =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("UserId"), out var id) ? id : null;

    private IActionResult UnauthorizedResult()
        => Unauthorized(new { success = false, message = "User is not authenticated." });

    private IActionResult TaskNotFound()
        => NotFound(new { success = false, message = "Task not found." });

    /// <summary>
    /// Loads a task only if the caller may at least VIEW its
    /// dependencies; otherwise 404 (a personal task's existence is
    /// never confirmed to anyone but its owner).
    /// </summary>
    private async Task<(Models.Task? Task, IActionResult? Error)> LoadViewableTaskAsync(
        int taskId, int userId, CancellationToken ct)
    {
        var task = await context.Tasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task == null)
        {
            return (null, TaskNotFound());
        }

        if (!await dependencies.CanViewDependenciesAsync(task, userId, ct))
        {
            return (null, TaskNotFound());
        }

        return (task, null);
    }

    private IActionResult ManageForbidden()
        => Forbid();

    private IActionResult DependencyConflict()
        => Conflict(new
        {
            success = false,
            message = "Dependencies were changed by another request. Please refresh and try again."
        });

    // --------------------------------------------------------
    // GET /api/Task/{taskId}/dependencies
    // --------------------------------------------------------

    [HttpGet("{taskId:int}/dependencies")]
    public async Task<IActionResult> GetDependencies(int taskId, CancellationToken ct)
    {
        var userId = CurrentUserId;
        if (userId == null) return UnauthorizedResult();

        var (task, error) = await LoadViewableTaskAsync(taskId, userId.Value, ct);
        if (error != null) return error;

        var data = await dependencies.BuildResponseAsync(task!, userId.Value, ct);
        return Ok(new { success = true, message = "Task dependencies loaded successfully.", data });
    }

    // --------------------------------------------------------
    // GET /api/Task/{taskId}/dependency-history
    // Links the system removed automatically (expired prerequisite).
    // They no longer affect the task, but stay visible as history.
    // --------------------------------------------------------

    [HttpGet("{taskId:int}/dependency-history")]
    public async Task<IActionResult> GetDependencyHistory(int taskId, CancellationToken ct)
    {
        var userId = CurrentUserId;
        if (userId == null) return UnauthorizedResult();

        var (task, error) = await LoadViewableTaskAsync(taskId, userId.Value, ct);
        if (error != null) return error;

        var data = await context.TaskDependencyLogs.AsNoTracking()
            .Where(log => log.TaskId == taskId)
            .OrderByDescending(log => log.CreatedAt)
            .Take(50)
            .Select(log => new
            {
                id = log.Id,
                taskId = log.TaskId,
                prerequisiteTaskId = log.DependsOnTaskId,
                prerequisiteTitle = log.PrerequisiteTitle,
                prerequisiteStatus = log.PrerequisiteStatus,
                action = log.Action,
                reason = log.Reason,
                createdAt = log.CreatedAt,
            })
            .ToListAsync(ct);

        return Ok(new
        {
            success = true,
            message = "Dependency history loaded successfully.",
            data
        });
    }

    // --------------------------------------------------------
    // POST /api/Task/{taskId}/dependencies  (add)
    // --------------------------------------------------------

    [HttpPost("{taskId:int}/dependencies")]
    public async Task<IActionResult> AddDependencies(
        int taskId, [FromBody] SetTaskDependenciesRequest? model, CancellationToken ct)
    {
        var userId = CurrentUserId;
        if (userId == null) return UnauthorizedResult();
        if (model?.DependsOnTaskIds == null)
            return BadRequest(new { success = false, message = "Request body with dependsOnTaskIds is required." });

        var wanted = model.DependsOnTaskIds.Distinct().ToList();
        if (wanted.Count == 0)
            return BadRequest(new { success = false, message = "Select at least one prerequisite task." });

        try
        {
            await using var transaction =
                await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            var task = await context.Tasks
                .FirstOrDefaultAsync(t => t.Id == taskId, ct);
            if (task == null) return TaskNotFound();
            if (!await dependencies.CanViewDependenciesAsync(task, userId.Value, ct)) return TaskNotFound();
            if (!await dependencies.CanManageDependenciesAsync(task, userId.Value, ct)) return ManageForbidden();

            var (validationError, statusCode) =
                await dependencies.ValidateDependencySetAsync(task, wanted, userId.Value, ct);
            if (validationError != null)
                return StatusCode(statusCode, new { success = false, message = validationError });

            var existing = await context.TaskDependencies
                .Where(d => d.TaskId == taskId && wanted.Contains(d.DependsOnTaskId))
                .ToListAsync(ct);
            var existingIds = existing.Select(d => d.DependsOnTaskId).ToHashSet();

            var now = DateTime.Now;
            foreach (var prerequisiteId in wanted.Where(id => !existingIds.Contains(id)))
            {
                context.TaskDependencies.Add(new TaskDependency
                {
                    TaskId = taskId,
                    DependsOnTaskId = prerequisiteId,
                    CreatedBy = userId.Value,
                    CreatedAt = now
                });
            }

            await context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            var data = await dependencies.BuildResponseAsync(task, userId.Value, ct);
            return Ok(new { success = true, message = "Task dependencies added successfully.", data });
        }
        catch (DbUpdateException)
        {
            // Unique-index race or a serialization/deadlock failure:
            // the changes were rolled back with the transaction.
            return DependencyConflict();
        }
        catch (Exception)
        {
            return StatusCode(500, new { success = false, message = "An internal server error occurred." });
        }
    }

    // --------------------------------------------------------
    // PUT /api/Task/{taskId}/dependencies  (replace all)
    // --------------------------------------------------------

    [HttpPut("{taskId:int}/dependencies")]
    public async Task<IActionResult> ReplaceDependencies(
        int taskId, [FromBody] SetTaskDependenciesRequest? model, CancellationToken ct)
    {
        var userId = CurrentUserId;
        if (userId == null) return UnauthorizedResult();
        if (model?.DependsOnTaskIds == null)
            return BadRequest(new { success = false, message = "Request body with dependsOnTaskIds is required." });

        var wanted = model.DependsOnTaskIds.Distinct().ToList();

        try
        {
            await using var transaction =
                await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            var task = await context.Tasks
                .FirstOrDefaultAsync(t => t.Id == taskId, ct);
            if (task == null) return TaskNotFound();
            if (!await dependencies.CanViewDependenciesAsync(task, userId.Value, ct)) return TaskNotFound();
            if (!await dependencies.CanManageDependenciesAsync(task, userId.Value, ct)) return ManageForbidden();

            // Validate the COMPLETE new set before touching the
            // existing rows — a rejected PUT leaves the current
            // dependencies exactly as they were.
            var (validationError, statusCode) =
                await dependencies.ValidateDependencySetAsync(task, wanted, userId.Value, ct);
            if (validationError != null)
                return StatusCode(statusCode, new { success = false, message = validationError });

            var existing = await context.TaskDependencies
                .Where(d => d.TaskId == taskId)
                .ToListAsync(ct);
            context.TaskDependencies.RemoveRange(existing);

            var now = DateTime.Now;
            foreach (var prerequisiteId in wanted)
            {
                context.TaskDependencies.Add(new TaskDependency
                {
                    TaskId = taskId,
                    DependsOnTaskId = prerequisiteId,
                    CreatedBy = userId.Value,
                    CreatedAt = now
                });
            }

            await context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            var data = await dependencies.BuildResponseAsync(task, userId.Value, ct);
            return Ok(new { success = true, message = "Task dependencies updated successfully.", data });
        }
        catch (DbUpdateException)
        {
            return DependencyConflict();
        }
        catch (Exception)
        {
            return StatusCode(500, new { success = false, message = "An internal server error occurred." });
        }
    }

    // --------------------------------------------------------
    // DELETE /api/Task/dependencies/{dependencyId}
    // --------------------------------------------------------

    [HttpDelete("dependencies/{dependencyId:int}")]
    public async Task<IActionResult> RemoveDependency(int dependencyId, CancellationToken ct)
    {
        var userId = CurrentUserId;
        if (userId == null) return UnauthorizedResult();

        try
        {
            await using var transaction =
                await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            var row = await context.TaskDependencies
                .FirstOrDefaultAsync(d => d.Id == dependencyId, ct);
            if (row == null)
                return NotFound(new { success = false, message = "Dependency not found." });

            var task = await context.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == row.TaskId, ct);
            if (task == null) return TaskNotFound();
            if (!await dependencies.CanViewDependenciesAsync(task, userId.Value, ct)) return TaskNotFound();
            if (!await dependencies.CanManageDependenciesAsync(task, userId.Value, ct)) return ManageForbidden();

            context.TaskDependencies.Remove(row);
            await context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            var data = await dependencies.BuildResponseAsync(task, userId.Value, ct);
            return Ok(new { success = true, message = "Dependency removed successfully.", data });
        }
        catch (DbUpdateException)
        {
            return DependencyConflict();
        }
        catch (Exception)
        {
            return StatusCode(500, new { success = false, message = "An internal server error occurred." });
        }
    }

    // --------------------------------------------------------
    // GET /api/Task/dependency-candidates
    // --------------------------------------------------------

    /// <summary>
    /// Eligible prerequisites for the dependent task's scope:
    /// without groupId the caller's own personal tasks, with
    /// groupId that group's tasks (caller must be its creator or a
    /// live member). Cancelled/Ignored tasks are excluded — they
    /// can never be added as prerequisites. excludeTaskId removes
    /// the task being edited (a task is never its own prerequisite);
    /// the server re-validates everything again on save regardless.
    /// </summary>
    [HttpGet("dependency-candidates")]
    public async Task<IActionResult> GetDependencyCandidates(
        [FromQuery] int? groupId, [FromQuery] int? excludeTaskId, CancellationToken ct)
    {
        var userId = CurrentUserId;
        if (userId == null) return UnauthorizedResult();

        try
        {
            if (groupId.HasValue)
            {
                var group = await context.GroupsUsers.AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == groupId.Value, ct);
                if (group == null)
                {
                    return NotFound(new { success = false, message = "Group not found." });
                }

                var canViewGroup = group.CreatedBy == userId.Value
                    || await dependencies.IsLiveGroupMemberAsync(groupId.Value, userId.Value, ct);
                if (!canViewGroup)
                {
                    return NotFound(new { success = false, message = "Group not found." });
                }
            }

            var candidates = await context.Tasks.AsNoTracking()
                .Where(t => groupId.HasValue
                    ? t.GroupId == groupId.Value
                    : t.GroupId == null && t.CreatedBy == userId.Value)
                // Expired tasks can never be completed, so they must never be
                // offered as a prerequisite — the dependent task would stay
                // blocked forever. Cancelled/Ignored are excluded for the same
                // reason.
                .Where(t => t.Status != "Cancelled"
                         && t.Status != "Ignored"
                         && t.Status != "Expired")
                .Where(t => !excludeTaskId.HasValue || t.Id != excludeTaskId.Value)
                .OrderBy(t => t.DueDate)
                .ThenBy(t => t.Id)
                .Select(t => new
                {
                    id = t.Id,
                    title = t.Title,
                    status = t.Status,
                    dueDate = t.DueDate,
                    dueTime = t.DueTime,
                    groupId = t.GroupId,
                    createdBy = t.CreatedBy,
                    assignedTo = t.AssignedTo
                })
                .ToListAsync(ct);

            var infos = await dependencies.GetInfosAsync(
                candidates.Select(c => c.id).ToList(), includeDependents: false, ct);
            var data = TaskDependencyService.Enrich(candidates, c => c.id, infos);

            return Ok(new { success = true, message = "Eligible prerequisite tasks loaded successfully.", data });
        }
        catch (Exception)
        {
            return StatusCode(500, new { success = false, message = "An internal server error occurred." });
        }
    }
}

/// <summary>Request body for POST/PUT /api/Task/{taskId}/dependencies.</summary>
public class SetTaskDependenciesRequest
{
    [MaxLength(100)]
    public List<int> DependsOnTaskIds { get; set; } = new();
}
