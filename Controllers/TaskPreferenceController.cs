using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Controllers
{
    /// <summary>
    /// ============================================================
    /// TASK PREFERENCES API
    /// ============================================================
    /// Settings -> Preferences -> Task Preferences.
    ///
    ///   GET    api/TaskPreference          -> active + full history
    ///   GET    api/TaskPreference/active   -> active only (cheap,
    ///                                         used to pre-fill forms)
    ///   POST   api/TaskPreference          -> save a new preference set
    ///   DELETE api/TaskPreference/{id}     -> remove one saved set
    ///
    /// Every action resolves the user from the JWT
    /// (ClaimTypes.NameIdentifier), so a client can never read or
    /// modify another user's preferences by sending a different id.
    ///
    /// Storage: dbo.TaskPreferences, created by
    /// database/TaskPreferences.sql (basic script, no migration).
    /// ============================================================
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class TaskPreferenceController : ControllerBase
    {
        private readonly TodoSmartAlertsContext _context;

        private readonly ILogger<TaskPreferenceController> _logger;

        public TaskPreferenceController(
            TodoSmartAlertsContext context,
            ILogger<TaskPreferenceController> logger)
        {
            _context = context;
            _logger = logger;
        }

        /// <summary>
        /// Resolves the logged-in user id exactly like UserController
        /// does: the NameIdentifier claim first, then a "UserId" claim
        /// for older tokens.
        /// </summary>
        private bool TryGetUserId(out int userId)
        {
            userId = 0;

            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (string.IsNullOrWhiteSpace(userIdClaim))
            {
                userIdClaim = User.FindFirst("UserId")?.Value;
            }

            return int.TryParse(userIdClaim, out userId);
        }

        // ========================================================
        // GET api/TaskPreference
        // Returns the active preference + every saved preference of
        // the logged-in user (newest first) for the List control.
        // ========================================================
        [HttpGet]
        public async Task<IActionResult> GetMine()
        {
            try
            {
                if (!TryGetUserId(out int userId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var data = await BuildPayloadAsync(userId);

                return Ok(new
                {
                    success = true,
                    message = "Task preferences loaded successfully.",
                    data
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load task preferences.");

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to load task preferences.",
                    error = "An internal server error occurred."
                });
            }
        }

        // ========================================================
        // GET api/TaskPreference/active
        // Only the current default. Returns data = null when the user
        // has never saved anything (client then keeps its own
        // defaults: Medium / reminder off / Personal).
        // ========================================================
        [HttpGet("active")]
        public async Task<IActionResult> GetActive()
        {
            try
            {
                if (!TryGetUserId(out int userId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var active = await _context.TaskPreferences
                    .AsNoTracking()
                    .Where(p => p.UserId == userId && p.IsActive)
                    .OrderByDescending(p => p.CreatedAt)
                    .ThenByDescending(p => p.Id)
                    .FirstOrDefaultAsync();

                return Ok(new
                {
                    success = true,
                    message = active == null
                        ? "No task preference saved yet."
                        : "Active task preference loaded.",
                    data = active == null ? null : Map(active)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load the active task preference.");

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to load the active task preference.",
                    error = "An internal server error occurred."
                });
            }
        }

        // ========================================================
        // POST api/TaskPreference
        // Body: { "priority": "High", "reminderEnabled": true,
        //         "taskType": "Group" }
        //
        // The previous active row is deactivated and a new active row
        // is inserted inside one transaction, so the user can never
        // end up with two (or zero) active rows.
        // ========================================================
        [HttpPost]
        public async Task<IActionResult> Save([FromBody] SaveTaskPreferenceDto dto)
        {
            try
            {
                if (dto == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                if (!TryGetUserId(out int userId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                // Null / blank falls back to the defaults (Medium, Personal);
                // a value that is present but unknown is rejected so the UI
                // learns about a typo instead of silently saving something else.
                if (!TaskPreferenceOptions.TryNormalizePriority(dto.Priority, out var priority))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Priority must be Low, Medium or High."
                    });
                }

                if (!TaskPreferenceOptions.TryNormalizeTaskType(dto.TaskType, out var taskType))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Task type must be Personal or Group."
                    });
                }

                await using var transaction =
                    await _context.Database.BeginTransactionAsync();

                // 1) The old default stops being the default.
                await _context.TaskPreferences
                    .Where(p => p.UserId == userId && p.IsActive)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(p => p.IsActive, false));

                // 2) The new preference becomes the default.
                var preference = new TaskPreference
                {
                    UserId = userId,

                    Priority = priority,

                    ReminderEnabled = dto.ReminderEnabled,

                    TaskType = taskType,

                    IsActive = true,

                    CreatedAt = DateTime.UtcNow
                };

                _context.TaskPreferences.Add(preference);

                await _context.SaveChangesAsync();

                await transaction.CommitAsync();

                var data = await BuildPayloadAsync(userId);

                return Ok(new
                {
                    success = true,
                    message = "Task preferences saved successfully.",
                    data
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save task preferences.");

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to save task preferences.",
                    error = "An internal server error occurred."
                });
            }
        }

        // ========================================================
        // DELETE api/TaskPreference/{id}
        // Removes one saved set that belongs to the caller. If the
        // removed row was the active one, the newest remaining row is
        // promoted back to active so the user always keeps a default
        // as long as any history is left.
        // ========================================================
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            try
            {
                if (!TryGetUserId(out int userId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var preference = await _context.TaskPreferences
                    .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId);

                if (preference == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task preference not found."
                    });
                }

                await using var transaction =
                    await _context.Database.BeginTransactionAsync();

                var wasActive = preference.IsActive;

                _context.TaskPreferences.Remove(preference);

                await _context.SaveChangesAsync();

                if (wasActive)
                {
                    var next = await _context.TaskPreferences
                        .Where(p => p.UserId == userId)
                        .OrderByDescending(p => p.CreatedAt)
                        .ThenByDescending(p => p.Id)
                        .FirstOrDefaultAsync();

                    if (next != null)
                    {
                        next.IsActive = true;

                        await _context.SaveChangesAsync();
                    }
                }

                await transaction.CommitAsync();

                var data = await BuildPayloadAsync(userId);

                return Ok(new
                {
                    success = true,
                    message = "Task preference deleted.",
                    data
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete task preference {Id}.", id);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to delete task preference.",
                    error = "An internal server error occurred."
                });
            }
        }

        // ========================================================
        // Shared response builder -> identical shape for GET / POST /
        // DELETE so the React Native screen has one parser:
        //   data.active -> the current default (or null)
        //   data.items  -> full history, newest first, numbered by the client
        // ========================================================
        private async Task<object> BuildPayloadAsync(int userId)
        {
            var items = await _context.TaskPreferences
                .AsNoTracking()
                .Where(p => p.UserId == userId)
                .OrderByDescending(p => p.CreatedAt)
                .ThenByDescending(p => p.Id)
                .ToListAsync();

            var active = items.FirstOrDefault(p => p.IsActive);

            return new
            {
                active = active == null ? null : Map(active),

                items = items.Select(Map).ToList(),

                total = items.Count
            };
        }

        /// <summary>
        /// One preference, shaped for the mobile client.
        /// <c>summary</c> is the exact string the list shows, e.g.
        /// "High – Reminder ON – Group", so the wording lives in one
        /// place instead of being repeated in the UI.
        /// </summary>
        private static object Map(TaskPreference p) => new
        {
            id = p.Id,

            userId = p.UserId,

            priority = p.Priority,

            reminderEnabled = p.ReminderEnabled,

            taskType = p.TaskType,

            isActive = p.IsActive,

            createdAt = p.CreatedAt,

            summary =
                $"{p.Priority} – Reminder {(p.ReminderEnabled ? "ON" : "OFF")} – {p.TaskType}"
        };

        /// <summary>Body accepted by POST api/TaskPreference.</summary>
        public class SaveTaskPreferenceDto
        {
            /// <summary>Low | Medium | High (case-insensitive).</summary>
            public string? Priority { get; set; } = TaskPreferenceOptions.Medium;

            /// <summary>Checkbox "Enable Reminder".</summary>
            public bool ReminderEnabled { get; set; }

            /// <summary>Personal | Group (case-insensitive).</summary>
            public string? TaskType { get; set; } = TaskPreferenceOptions.Personal;
        }
    }
}
