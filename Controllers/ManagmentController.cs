using TODOLISTAPI.Services;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Controllers
{
    // ============================================================
    // MANAGEMENT API — creating and editing the things that carry
    // work between people: tasks, groups, group members, forwards.
    //
    // FIXED IN THIS REVISION
    //   1. TEMPORARY MEMBERS (24h):
    //        POST   {groupId}/members/temporary
    //        DELETE {groupId}/members/temporary/{memberId}
    //      Expiry is enforced on every read (TemporaryMembers.WhereLive)
    //      and reclaimed by Services/TemporaryMemberSweeper.
    //   2. Member counting / de-duplication now counts LIVE members
    //      only, so an expired guest frees its seat immediately.
    //   3. ForwardTask no longer trusts client-supplied user IDs. A
    //      target must be a live member of the task's group, or one of
    //      the caller's accepted contacts. Previously any active user
    //      ID could be pushed a task.
    //   4. UpdateGroupMember: any group member could edit ANY member
    //      (including an Admin). Now: group creator may edit anyone;
    //      other members may only edit permanent members. Guest edits
    //      are creator-only.
    //   5. AddMember no longer overwrites a registered user's stored
    //      name, and no longer accepts a name that blanks it out.
    //   6. Consistent 401 semantics, and DB errors now surface as 500
    //      with a logged exception instead of a bare 500 blob.
    // ============================================================
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class ManagmentController : ControllerBase
    {
        private readonly TodoSmartAlertsContext _context;

        public ManagmentController(TodoSmartAlertsContext context, TaskAssignmentService taskAssignment)
        {
            _context = context;
            _taskAssignment = taskAssignment;
        }

        // Nearest-member assignment engine (Feature 8). Used to start the
        // sequential offer queue when a task is created with the
        // "assign to nearest member" method, and to cancel an in-flight
        // process when a task is edited (destination/manual assignee).
        private readonly TaskAssignmentService _taskAssignment;

        // Max members per group, including the creator.
        private const int MaxGroupMembers = 10;

        private const int MaxTitleLength = 300;

        private ILogger<ManagmentController> Logger =>
            HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>();

        // ============================================================
        // CURRENT USER
        // ============================================================
        private bool TryGetCurrentUserId(out int userId)
        {
            userId = 0;

            var userIdClaim = User.FindFirst("UserId")?.Value;

            if (string.IsNullOrWhiteSpace(userIdClaim))
            {
                userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            }

            return int.TryParse(userIdClaim, out userId);
        }

        // ============================================================
        // GROUPS THE CALLER MAY ACT IN
        // Creator OR live member. Used by every authorisation check so
        // an expired guest silently loses access.
        // ============================================================
        private IQueryable<int> AccessibleGroupIds(int userId, DateTime nowPkt)
        {
            return _context.GroupsUsers
                .Where(g =>
                    g.CreatedBy == userId ||
                    g.GroupMembers.Any(m =>
                        m.UserId == userId &&
                        (!m.IsTemporary ||
                         (m.ExpiresAtUtc != null && m.ExpiresAtUtc > nowPkt))))
                .Select(g => g.Id);
        }

        // ============================================================
        // WHO MAY RECEIVE A TASK?
        // One allow-list used by task creation AND forwarding, so a
        // client-supplied ID can never become an authorisation.
        //   * group task  -> live members of that group
        //   * contact task -> the caller's accepted contacts
        // ============================================================
        private async Task<HashSet<int>> AllowedRecipientIdsAsync(
            int currentUserId,
            int? groupId,
            CancellationToken cancellationToken)
        {
            if (groupId.HasValue)
            {
                var nowPkt = AppClock.Now;

                var memberIds = await _context.GroupMembers
                    .Where(m => m.GroupId == groupId.Value && m.UserId != null)
                    .WhereLive(nowPkt)
                    .Select(m => m.UserId!.Value)
                    .Distinct()
                    .ToListAsync(cancellationToken);

                return memberIds.ToHashSet();
            }

            var directory = await TaskRecipientDirectory.LoadAsync(
                _context, currentUserId, cancellationToken);

            return directory.Contacts.Select(c => c.UserId).ToHashSet();
        }

        // ============================================================
        // NOTIFICATION HELPER
        // One shape everywhere so the inbox icon/type never drifts.
        // ============================================================
        private void QueueNotification(
            int taskId,
            int userId,
            int? senderId,
            string type,
            string message)
        {
            _context.Notifications.Add(new Notification
            {
                TaskId = taskId,
                UserId = userId,
                SenderId = senderId,
                Type = type,
                Message = message,
                IsRead = false,
                SentAt = AppClock.Now
            });
        }

        private static IActionResult InternalError() =>
            new StatusCodeResult(StatusCodes.Status500InternalServerError);


        // ############################################################
        // ##  GROUP MEMBERS                                         ##
        // ############################################################

        // ============================================================
        // POST: api/Managment/{groupId}/members
        // Adds a PERMANENT member (existing behaviour, now temp-aware).
        // ============================================================
        [HttpPost("{groupId}/members")]
        public async Task<IActionResult> AddMember(int groupId, [FromBody] AddGroupMemberDto model)
        {
            try
            {
                if (!TryGetCurrentUserId(out int loggedInUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                if (model == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                if (string.IsNullOrWhiteSpace(model.Name))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Member name is required."
                    });
                }

                if (!model.UserId.HasValue && string.IsNullOrWhiteSpace(model.Phone))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Phone number is required."
                    });
                }

                var group = await _context.GroupsUsers
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group not found."
                    });
                }

                var nowPkt = AppClock.Now;

                bool canAddMembers = group.CreatedBy == loggedInUserId ||
                    await _context.GroupMembers
                        .Where(x => x.GroupId == groupId && x.UserId == loggedInUserId)
                        .WhereLive(nowPkt)
                        .AnyAsync();

                if (!canAddMembers)
                {
                    return Forbid();
                }

                // ---- CAP: LIVE members only --------------------------------
                // An expired guest is no longer a member, even if the
                // sweeper has not reclaimed the row yet.
                int currentMemberCount = await _context.GroupMembers
                    .Where(x => x.GroupId == groupId)
                    .WhereLive(nowPkt)
                    .CountAsync();

                if (currentMemberCount >= MaxGroupMembers)
                {
                    return BadRequest(new
                    {
                        success = false,
                        code = "GROUP_FULL",
                        message = "This group already has the maximum of 10 members."
                    });
                }

                string phone = model.Phone?.Trim() ?? "";

                if (model.UserId.HasValue)
                {
                    var selectedUser = await _context.Users
                        .FirstOrDefaultAsync(x => x.Id == model.UserId.Value && x.IsActive == true);

                    if (selectedUser == null)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Selected user does not exist."
                        });
                    }

                    // FIXED: only derive the display name when the caller did
                    // not supply one. The old code overwrote the submitted
                    // name unconditionally, so a registered member could never
                    // keep an alias.
                    model.Name = string.IsNullOrWhiteSpace(model.Name)
                        ? $"{selectedUser.FirstName} {selectedUser.LastName}".Trim()
                        : model.Name.Trim();

                    phone = string.IsNullOrWhiteSpace(selectedUser.PhoneNumber)
                        ? phone
                        : selectedUser.PhoneNumber!.Trim();

                    bool alreadyMember = await _context.GroupMembers
                        .Where(x => x.GroupId == groupId)
                        .WhereLive(nowPkt)
                        .AnyAsync(x => x.UserId == model.UserId.Value);

                    if (alreadyMember)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "This user is already a member of the group."
                        });
                    }
                }
                else
                {
                    // Duplicate phone: only live rows count, so a guest whose
                    // 24 hours expired can be invited again straight away.
                    bool phoneExists = await _context.GroupMembers
                        .Where(x => x.GroupId == groupId && x.Phone == phone)
                        .WhereLive(nowPkt)
                        .AnyAsync();

                    if (phoneExists)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "This phone number already exists in the selected group."
                        });
                    }
                }

                var member = new GroupMember
                {
                    GroupId = groupId,
                    UserId = model.UserId,
                    Name = model.Name.Trim(),
                    Phone = phone,
                    Role = "Member",
                    AddedAt = AppClock.Now,
                    IsTemporary = false,
                    ExpiresAtUtc = null,
                    AddedBy = loggedInUserId
                };

                _context.GroupMembers.Add(member);

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Member added successfully.",
                    data = new
                    {
                        id = member.Id,
                        groupId = member.GroupId,
                        userId = member.UserId,
                        name = member.Name,
                        phone = member.Phone,
                        role = member.Role,
                        isRegistered = member.UserId != null,

                        // Temporary membership fields, always present so the
                        // client can read one shape for every row.
                        isTemporary = false,
                        expiresAtUtc = (DateTime?)null,
                        hoursRemaining = (int?)null
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "AddMember failed for group {GroupId}", groupId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }

        // ============================================================
        // POST: api/Managment/{groupId}/members/temporary
        //
        // Adds a TEMPORARY member that is removed automatically 24
        // hours after creation.
        //
        //   * the window is fixed at 24h (TemporaryMembers.Window) —
        //     the client cannot ask for longer;
        //   * TWO kinds of temporary member are supported:
        //       - external guest: send Name + Phone, no UserId;
        //       - registered app user: send Name + Phone + UserId.
        //     A registered user keeps their normal capabilities for the
        //     24 hours (they receive group tasks, mentions and
        //     notifications) and then loses group access when the row
        //     expires — exactly like being removed from the group;
        //   * a registered user can only be invited if they are one of
        //     your accepted contacts (or you), so no account can be
        //     force-added by guessing an ID;
        //   * caller must be the creator or a live member;
        //   * the 10-member cap and the duplicate check both ignore
        //     already-expired guests.
        // ============================================================
        [HttpPost("{groupId}/members/temporary")]
        public async Task<IActionResult> AddTemporaryMember(
            int groupId,
            [FromBody] AddTemporaryGroupMemberDto model)
        {
            try
            {
                if (!TryGetCurrentUserId(out int loggedInUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                if (model == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                string name = (model.Name ?? "").Trim();
                string phone = (model.Phone ?? "").Trim();

                if (name.Length is < 1 or > TemporaryMembers.NameMaxLength)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message =
                            $"Member name is required (max {TemporaryMembers.NameMaxLength} characters)."
                    });
                }

                // Phone is mandatory for a guest. When a registered account is
                // being invited we fall back to the number on that account, so
                // one form serves both cases.
                bool invitingRegisteredUser = model.UserId.HasValue;

                if (!invitingRegisteredUser &&
                    phone.Length is < 7 or > TemporaryMembers.PhoneMaxLength)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Enter a valid phone number (7 to 20 characters)."
                    });
                }

                var group = await _context.GroupsUsers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group not found."
                    });
                }

                var nowPkt = AppClock.Now;

                bool canAddMembers = group.CreatedBy == loggedInUserId ||
                    await _context.GroupMembers
                        .Where(x => x.GroupId == groupId && x.UserId == loggedInUserId)
                        .WhereLive(nowPkt)
                        .AnyAsync();

                if (!canAddMembers)
                {
                    return Forbid();
                }

                int liveMemberCount = await _context.GroupMembers
                    .Where(x => x.GroupId == groupId)
                    .WhereLive(nowPkt)
                    .CountAsync();

                if (liveMemberCount >= MaxGroupMembers)
                {
                    return BadRequest(new
                    {
                        success = false,
                        code = "GROUP_FULL",
                        message = "This group already has the maximum of 10 members."
                    });
                }

                // ---- registered user? same consent rules as a permanent add ----
                if (invitingRegisteredUser)
                {
                    var selectedUser = await _context.Users
                        .FirstOrDefaultAsync(x => x.Id == model.UserId!.Value &&
                                                  x.IsActive == true);

                    if (selectedUser == null)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Selected user does not exist."
                        });
                    }

                    bool alreadyMember = await _context.GroupMembers
                        .Where(x => x.GroupId == groupId)
                        .WhereLive(nowPkt)
                        .AnyAsync(x => x.UserId == model.UserId!.Value);

                    if (alreadyMember)
                    {
                        return Conflict(new
                        {
                            success = false,
                            message = "This user is already a member of the group."
                        });
                    }

                    // Reuse the permanent-add rule: a registered account may
                    // only be pulled into a group you could already assign work
                    // to (creator, or one of your accepted contacts). This stops
                    // an arbitrary account from being force-added for 24 hours.
                    bool canReachUser =
                        selectedUser.Id == loggedInUserId ||
                        (await TaskRecipientDirectory.LoadAsync(
                             _context, loggedInUserId, HttpContext.RequestAborted))
                         .Contacts.Any(c => c.UserId == selectedUser.Id);

                    if (!canReachUser)
                    {
                        return StatusCode(403, new
                        {
                            success = false,
                            message = "You can only add a registered user who is one of your accepted contacts."
                        });
                    }

                    // Keep the account's own number for duplicate detection and
                    // display; never overwrite the account's stored name.
                    phone = string.IsNullOrWhiteSpace(selectedUser.PhoneNumber)
                        ? phone
                        : selectedUser.PhoneNumber!.Trim();
                }

                if (phone.Length > TemporaryMembers.PhoneMaxLength)
                {
                    phone = phone[..TemporaryMembers.PhoneMaxLength];
                }

                // Duplicate check counts LIVE members only, so a guest whose
                // window closed frees the slot immediately. For a registered
                // user the account ID is the stronger identity, so check both.
                bool phoneExists = await _context.GroupMembers
                    .Where(x => x.GroupId == groupId && x.Phone == phone)
                    .WhereLive(nowPkt)
                    .AnyAsync();

                if (phoneExists)
                {
                    return Conflict(new
                    {
                        success = false,
                        message = "This phone number is already a member of the group."
                    });
                }

                var expiresAtUtc = TemporaryMembers.ExpiryForNow();

                var member = new GroupMember
                {
                    GroupId = groupId,
                    UserId = model.UserId,             // set for a registered user
                    Name = name,
                    Phone = phone,
                    Role = "Guest",                    // column is varchar(10)
                    AddedAt = AppClock.Now,            // schema convention, local
                    IsTemporary = true,
                    ExpiresAtUtc = expiresAtUtc,       // UTC only
                    AddedBy = loggedInUserId
                };

                _context.GroupMembers.Add(member);

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message =
                        $"Temporary member added. {name} will be removed automatically on " +
                        $"{AppClock.FormatForDisplay(expiresAtUtc)}.",
                    data = new
                    {
                        id = member.Id,
                        groupId = member.GroupId,
                        userId = member.UserId,
                        name = member.Name,
                        phone = member.Phone,
                        role = member.Role,
                        isRegistered = member.UserId != null,
                        isTemporary = true,
                        addedAt = member.AddedAt,
                        addedBy = member.AddedBy,
                        expiresAtUtc = member.ExpiresAtUtc,
                        hoursRemaining = TemporaryMembers.HoursRemaining(
                            true, member.ExpiresAtUtc, nowPkt)
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "AddTemporaryMember failed for group {GroupId}", groupId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }

        // ============================================================
        // DELETE: api/Managment/{groupId}/members/temporary/{memberId}
        //
        // Removes a temporary member before the 24 hours are up.
        // Permanent members are refused here on purpose — they have
        // their own removal path and must not be deleted by accident
        // from the guest screen.
        // ============================================================
        [HttpDelete("{groupId}/members/temporary/{memberId:int}")]
        public async Task<IActionResult> RemoveTemporaryMember(int groupId, int memberId)
        {
            try
            {
                if (!TryGetCurrentUserId(out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var group = await _context.GroupsUsers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group not found."
                    });
                }

                var nowPkt = AppClock.Now;

                bool canRemove = group.CreatedBy == currentUserId ||
                    await _context.GroupMembers
                        .Where(x => x.GroupId == groupId && x.UserId == currentUserId)
                        .WhereLive(nowPkt)
                        .AnyAsync();

                if (!canRemove)
                {
                    return Forbid();
                }

                var member = await _context.GroupMembers
                    .FirstOrDefaultAsync(m => m.Id == memberId && m.GroupId == groupId);

                if (member == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group member not found."
                    });
                }

                if (!member.IsTemporary)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This is a permanent member and cannot be removed from here."
                    });
                }

                // Release any open group task the guest still holds so the
                // work returns to the pool instead of vanishing with them.
                if (member.UserId is int departingUserId)
                {
                    await _context.Tasks
                        .Where(t => t.GroupId == groupId &&
                                    t.AssignedTo == departingUserId &&
                                    t.Status != "Done")
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(t => t.AssignedTo, (int?)null)
                            .SetProperty(t => t.UpdatedAt, AppClock.Now));
                }

                _context.GroupMembers.Remove(member);

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Temporary member removed.",
                    data = new { id = memberId, groupId }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "RemoveTemporaryMember failed for {GroupId}/{MemberId}",
                    groupId, memberId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }

        // ============================================================
        // DELETE: api/Managment/group/{groupId}/members/{memberId}
        //
        // Removes a PERMANENT member from the group — the removal path
        // the temporary endpoint above refers to. The permission rule
        // and the open-task release are identical to temporary removal;
        // temporary rows themselves still go through the endpoint above.
        // ============================================================
        [HttpDelete("group/{groupId}/members/{memberId:int}")]
        public async Task<IActionResult> RemoveGroupMember(int groupId, int memberId)
        {
            try
            {
                if (!TryGetCurrentUserId(out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var group = await _context.GroupsUsers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group not found."
                    });
                }

                var nowPkt = AppClock.Now;

                bool canRemove = group.CreatedBy == currentUserId ||
                    await _context.GroupMembers
                        .Where(x => x.GroupId == groupId && x.UserId == currentUserId)
                        .WhereLive(nowPkt)
                        .AnyAsync();

                if (!canRemove)
                {
                    return Forbid();
                }

                var member = await _context.GroupMembers
                    .FirstOrDefaultAsync(m => m.Id == memberId && m.GroupId == groupId);

                if (member == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group member not found."
                    });
                }

                if (member.IsTemporary)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "This is a temporary member; remove it with the temporary-member option."
                    });
                }

                // Release any open group task the departing member still
                // holds so the work returns to the pool (same as above).
                if (member.UserId is int departingUserId)
                {
                    await _context.Tasks
                        .Where(t => t.GroupId == groupId &&
                                    t.AssignedTo == departingUserId &&
                                    t.Status != "Done")
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(t => t.AssignedTo, (int?)null)
                            .SetProperty(t => t.UpdatedAt, AppClock.Now));
                }

                _context.GroupMembers.Remove(member);

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Member removed from group.",
                    data = new { id = memberId, groupId }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "RemoveGroupMember failed for {GroupId}/{MemberId}",
                    groupId, memberId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }

        // ============================================================
        // PUT: api/Managment/group/{groupId}/members/{memberId}
        //
        // FIXED AUTHORISATION. Previously:
        //     canEdit = creator || AnyAsync(member of group)
        // which let ANY member rename ANY other member, including the
        // Admin. Now:
        //     * the group creator may edit anyone;
        //     * any other member may edit PERMANENT members with a_user_id
        //     * a temporary (guest) row is creator-only, because its
        //       phone number controls where its reminders go.
        // ============================================================
        [HttpPut("group/{groupId}/members/{memberId}")]
        public async Task<IActionResult> UpdateGroupMember(
            int groupId,
            int memberId,
            [FromBody] UpdateGroupMemberDto model)
        {
            try
            {
                if (!TryGetCurrentUserId(out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                if (model == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                var group = await _context.GroupsUsers
                    .FirstOrDefaultAsync(g => g.Id == groupId);

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group not found."
                    });
                }

                bool isGroupCreator = group.CreatedBy == currentUserId;

                var nowPkt = AppClock.Now;

                bool isLiveMember = await _context.GroupMembers
                    .Where(x => x.GroupId == groupId && x.UserId == currentUserId)
                    .WhereLive(nowPkt)
                    .AnyAsync();

                var member = await _context.GroupMembers
                    .FirstOrDefaultAsync(m => m.Id == memberId && m.GroupId == groupId);

                if (member == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group member not found."
                    });
                }

                // Guests are an organiser concern only.
                bool canEdit = isGroupCreator || (isLiveMember && !member.IsTemporary);

                if (!canEdit)
                {
                    return Forbid();
                }

                string name = (model.Name ?? "").Trim();

                if (string.IsNullOrWhiteSpace(name))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Member name is required."
                    });
                }

                if (name.Length > 150)
                {
                    name = name[..150];
                }

                if (member.UserId != null)
                {
                    // A registered account owns its name and phone. Only the
                    // group creator may set a private alias for it, and the
                    // account's phone is never editable from here.
                    if (isGroupCreator)
                    {
                        member.Name = name;
                    }
                }
                else
                {
                    string phone = (model.Phone ?? "").Trim();

                    if (phone.Length is < 7 or > 20)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Enter a valid phone number (7 to 20 characters)."
                        });
                    }

                    bool phoneExists = await _context.GroupMembers
                        .Where(x => x.GroupId == groupId &&
                                    x.Id != memberId &&
                                    x.Phone == phone)
                        .WhereLive(nowPkt)
                        .AnyAsync();

                    if (phoneExists)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "This phone number already exists in the selected group."
                        });
                    }

                    member.Name = name;
                    member.Phone = phone;
                }

                await _context.SaveChangesAsync();

                var user = member.UserId != null
                    ? await _context.Users
                        .Where(u => u.Id == member.UserId.Value)
                        .Select(u => new { u.Email, u.PhoneNumber })
                        .FirstOrDefaultAsync()
                    : null;

                return Ok(new
                {
                    success = true,
                    message = "Member profile updated successfully.",
                    data = new
                    {
                        id = member.Id,
                        userId = member.UserId,
                        name = member.Name,
                        firstName = member.UserId != null ? null : member.Name,
                        lastName = "",
                        email = user?.Email,
                        phone = member.UserId != null
                            ? user?.PhoneNumber
                            : member.Phone,
                        role = member.Role,
                        isRegistered = member.UserId != null,
                        addedAt = member.AddedAt,

                        isTemporary = member.IsTemporary,
                        expiresAtUtc = member.ExpiresAtUtc,
                        hoursRemaining = TemporaryMembers.HoursRemaining(
                            member.IsTemporary, member.ExpiresAtUtc, nowPkt)
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "UpdateGroupMember failed for {GroupId}/{MemberId}",
                    groupId, memberId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }

        // ============================================================
        // GET: api/Managment/group/{groupId}/members
        //
        // FIXED: expired guests are filtered out and the response now
        // carries isTemporary / expiresAtUtc / hoursRemaining, which
        // GroupMember.js already tries to render.
        // ============================================================
        [HttpGet("group/{groupId}/members")]
        public async Task<IActionResult> GetGroupMembers(int groupId)
        {
            try
            {
                if (!TryGetCurrentUserId(out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var nowPkt = AppClock.Now;

                var group = await _context.GroupsUsers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g =>
                        g.Id == groupId &&
                        (g.CreatedBy == currentUserId ||
                         g.GroupMembers.Any(m =>
                             m.UserId == currentUserId &&
                             (!m.IsTemporary ||
                              (m.ExpiresAtUtc != null && m.ExpiresAtUtc > nowPkt)))));

                if (group == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Group not found or you are not a member of this group."
                    });
                }

                var members = await _context.GroupMembers
                    .AsNoTracking()
                    .Where(m => m.GroupId == groupId)
                    .WhereLive(nowPkt)
                    .Include(m => m.User)
                    .Select(m => new
                    {
                        id = m.Id,
                        userId = m.UserId,

                        name = m.UserId != null
                            ? (!string.IsNullOrWhiteSpace(m.Name)
                                ? m.Name
                                : ((m.User!.FirstName ?? "") + " " + (m.User!.LastName ?? "")).Trim())
                            : (m.Name ?? "External Member"),

                        firstName = m.UserId != null
                            ? (!string.IsNullOrWhiteSpace(m.Name)
                                ? m.Name
                                : m.User!.FirstName)
                            : m.Name,

                        lastName = m.UserId != null
                            ? m.User!.LastName
                            : "",

                        email = m.UserId != null
                            ? m.User!.Email
                            : null,

                        phone = m.UserId != null
                            ? m.User!.PhoneNumber
                            : m.Phone,

                        role = m.Role,

                        isRegistered = m.UserId != null,

                        addedAt = m.AddedAt,

                        // -------- temporary membership --------
                        isTemporary = m.IsTemporary,

                        expiresAtUtc = m.ExpiresAtUtc,

                        addedBy = m.AddedBy,

                        hoursRemaining = (!m.IsTemporary || m.ExpiresAtUtc == null)
                            ? (int?)null
                            : (int?)EF.Functions.DateDiffHour(
                                nowPkt, m.ExpiresAtUtc.Value)
                    })
                    .OrderBy(m => m.isTemporary)      // permanent members first
                    .ThenBy(m => m.name)
                    .ToListAsync();

                return Ok(new
                {
                    success = true,

                    data = new
                    {
                        groupId = group.Id,
                        groupName = group.Name,
                        totalMembers = members.Count,
                        temporaryMembers = members.Count(m => m.isTemporary),
                        permanentMembers = members.Count(m => !m.isTemporary),
                        members = members
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "GetGroupMembers failed for group {GroupId}", groupId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to load group members."
                });
            }
        }


        // ############################################################
        // ##  TASK RECIPIENTS                                        ##
        // ############################################################

        // ============================================================
        // GET: api/Managment/task-recipients
        // The dropdown source: accepted contacts + groups the caller
        // may assign to. Unchanged contract.
        // ============================================================
        [HttpGet("task-recipients")]
        public async Task<IActionResult> GetTaskRecipients(CancellationToken cancellationToken)
        {
            if (!TryGetCurrentUserId(out int userId))
            {
                return Unauthorized(new
                {
                    success = false,
                    message = "Invalid or expired token."
                });
            }

            var directory = await TaskRecipientDirectory.LoadAsync(
                _context, userId, cancellationToken);

            return Ok(new
            {
                success = true,
                data = new
                {
                    currentUserId = userId,
                    contacts = directory.Contacts,
                    groups = directory.Groups
                }
            });
        }


        // ############################################################
        // ##  TASKS                                                  ##
        // ############################################################

        // ============================================================
        // POST: api/Managment/task
        // Creates a task. Every validation from the original is kept;
        // the authorisation allow-list is the shared one.
        // ============================================================
        [HttpPost("task")]
        public async Task<IActionResult> CreateTask([FromBody] CreateTaskDto model)
        {
            try
            {
                if (model == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                // -------------------- field validation --------------------
                if (model.Title?.Trim().Length > MaxTitleLength)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Title must be {MaxTitleLength} characters or fewer."
                    });
                }

                if (string.IsNullOrWhiteSpace(model.Title))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Title is required."
                    });
                }

                if (string.IsNullOrWhiteSpace(model.Description))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Description is required."
                    });
                }

                if (!model.IsTimeBased.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Select either a time-based or non-time-based schedule."
                    });
                }

                if (!model.DueDate.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "DueDate is required for a new task."
                    });
                }

                if (model.IsTimeBased.Value && !model.DueTime.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "DueTime is required for a time-based task."
                    });
                }

                if (!model.IsTimeBased.Value && model.DueTime.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "DueTime must be empty for a non-time-based task."
                    });
                }

                // A past due date/time would expire the task the moment it
                // is created (the expiry sweep marks it Expired and the
                // dashboards hide it), so reject it at creation instead.
                // Wall-clock comparison matches the app's existing
                // local date/time convention (see TaskExpiryService).
                if (model.IsTimeBased.Value)
                {
                    var dueDateTime = model.DueDate.Value.ToDateTime(model.DueTime!.Value);
                    if (dueDateTime <= AppClock.Now)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Due date and time must be in the future. Please choose a future due date and time."
                        });
                    }
                }
                else if (model.DueDate.Value < AppClock.Today)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Due date cannot be in the past. Please choose today or a future date."
                    });
                }

                if (model.Latitude.HasValue != model.Longitude.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Latitude and Longitude must be supplied together."
                    });
                }

                if (model.Latitude is < -90 or > 90)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Latitude must be between -90 and 90."
                    });
                }

                if (model.Longitude is < -180 or > 180)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Longitude must be between -180 and 180."
                    });
                }

                if (model.GeofenceRadiusMeters is <= 0 or > 100000)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "GeofenceRadiusMeters must be between 1 and 100000."
                    });
                }

                if (model.IsGroupArrival &&
                    (!model.GroupId.HasValue || model.AssignedTo.HasValue ||
                     !model.Latitude.HasValue || !model.Longitude.HasValue ||
                     model.GeofenceRadiusMeters is not (100 or 200 or 500)))
                {
                    return BadRequest(new { success = false, message = "Arrival tasks require a group, destination, and a radius of 100, 200, or 500 metres." });
                }

                // -------------------- building / destination stages (optional) --------------------
                bool buildingPointProvided = model.BuildingLatitude.HasValue || model.BuildingLongitude.HasValue;
                bool destinationPointProvided = model.DestinationLatitude.HasValue || model.DestinationLongitude.HasValue;

                if (buildingPointProvided && (!model.BuildingLatitude.HasValue || !model.BuildingLongitude.HasValue))
                {
                    return BadRequest(new { success = false, message = "Building point requires both BuildingLatitude and BuildingLongitude." });
                }

                if (destinationPointProvided && (!model.DestinationLatitude.HasValue || !model.DestinationLongitude.HasValue))
                {
                    return BadRequest(new { success = false, message = "Destination point requires both DestinationLatitude and DestinationLongitude." });
                }

                if (model.BuildingLatitude is < -90 or > 90 || model.DestinationLatitude is < -90 or > 90)
                {
                    return BadRequest(new { success = false, message = "Latitude must be between -90 and 90." });
                }

                if (model.BuildingLongitude is < -180 or > 180 || model.DestinationLongitude is < -180 or > 180)
                {
                    return BadRequest(new { success = false, message = "Longitude must be between -180 and 180." });
                }

                if (model.BuildingGeofenceRadiusMeters is < GroupArrival.MinStageRadiusMeters or > GroupArrival.MaxStageRadiusMeters)
                {
                    return BadRequest(new { success = false, message = $"BuildingGeofenceRadiusMeters must be between {GroupArrival.MinStageRadiusMeters} and {GroupArrival.MaxStageRadiusMeters}." });
                }

                if (model.DestinationGeofenceRadiusMeters is < GroupArrival.MinStageRadiusMeters or > GroupArrival.MaxStageRadiusMeters)
                {
                    return BadRequest(new { success = false, message = $"DestinationGeofenceRadiusMeters must be between {GroupArrival.MinStageRadiusMeters} and {GroupArrival.MaxStageRadiusMeters}." });
                }

                if (!model.IsGroupArrival && (buildingPointProvided || destinationPointProvided))
                {
                    return BadRequest(new { success = false, message = "Building/destination stages are only available on group arrival tasks." });
                }

                // -------------------- recurrence (optional) --------------------
                // Absent / null / "None" keeps the request exactly as it was
                // before this feature existed: a one-off task, no series row.
                // Absent field  -> "" (no series, the historical behaviour)
                // Invalid value -> null -> rejected below.
                var recurrenceType = model.RecurrenceType == null
                    ? string.Empty
                    : TaskRecurrenceService.NormaliseType(model.RecurrenceType);

                if (recurrenceType == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "RecurrenceType must be Daily, Weekly, Monthly, or empty for a task that does not repeat."
                    });
                }

                var recurrenceDays = (model.RecurrenceDaysOfWeek ?? new List<int>())
                    .Distinct()
                    .OrderBy(day => day)
                    .ToList();

                var isRecurring = recurrenceType.Length > 0;

                if (isRecurring)
                {
                    // A group-arrival task is a single physical event: every
                    // required member has to arrive at one place at one time.
                    // Repeating it would also collide with the arrival
                    // completion transaction, so it is refused here rather
                    // than silently ignored.
                    if (model.IsGroupArrival)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Arrival tasks cannot repeat. Create the arrival task without a recurrence rule."
                        });
                    }

                    var ruleError = TaskRecurrenceService.ValidateRule(
                        recurrenceType, recurrenceDays, model.RecurrenceDayOfMonth);

                    if (ruleError != null)
                    {
                        return BadRequest(new { success = false, message = ruleError });
                    }
                }

                // -------------------- assignment method (Feature 8) ----------
                // "manual" (default, existing behaviour) or "nearest" — the new
                // sequential nearest-member offer flow. Absent/null field means
                // every existing client keeps working unchanged.
                var assignmentMethod = string.IsNullOrWhiteSpace(model.AssignmentMethod)
                    ? "manual"
                    : model.AssignmentMethod.Trim().ToLowerInvariant();

                if (assignmentMethod is not ("manual" or "nearest"))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "AssignmentMethod must be 'manual' or 'nearest'."
                    });
                }

                var isNearestAssignment = assignmentMethod == "nearest";

                if (isNearestAssignment)
                {
                    if (!model.GroupId.HasValue)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Nearest-member assignment is only available for group tasks."
                        });
                    }

                    if (!model.Latitude.HasValue || !model.Longitude.HasValue)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "A destination location is required for nearest-member assignment."
                        });
                    }

                    if (model.AssignedTo.HasValue)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Choose either nearest-member assignment or a manual assignee, not both."
                        });
                    }

                    if (model.IsGroupArrival)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Arrival tasks already use the group arrival system."
                        });
                    }

                    if (isRecurring)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Recurring tasks cannot use nearest-member assignment. Create the task without a recurrence rule."
                        });
                    }
                }

                if (!TryGetCurrentUserId(out int loggedInUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                if (model.GroupId.HasValue && model.AssignedTo.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Select either one contact or one group, not both."
                    });
                }

                if (model.AssignedTo is <= 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "AssignedTo must be a valid user ID."
                    });
                }

                // Assigning to yourself is stored as a self task.
                int? assignedTo = model.AssignedTo == loggedInUserId
                    ? null
                    : model.AssignedTo;

                var nowPkt = AppClock.Now;

                // -------------------- group authorisation --------------------
                if (model.GroupId.HasValue)
                {
                    bool groupExists = await _context.GroupsUsers
                        .AnyAsync(g => g.Id == model.GroupId.Value);

                    if (!groupExists)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Selected group does not exist."
                        });
                    }

                    bool canUseGroup = await AccessibleGroupIds(loggedInUserId, nowPkt)
                        .AnyAsync(id => id == model.GroupId.Value);

                    if (!canUseGroup)
                    {
                        return Forbid();
                    }
                }

                // -------------------- recipient authorisation --------------------
                if (assignedTo.HasValue)
                {
                    var allowed = await AllowedRecipientIdsAsync(
                        loggedInUserId, null, HttpContext.RequestAborted);

                    if (!allowed.Contains(assignedTo.Value))
                    {
                        return StatusCode(403, new
                        {
                            success = false,
                            message = "Select an active registered contact from your contact list."
                        });
                    }
                }

                // -------------------- mentions --------------------
                var mentionIds = (model.MentionedUserIds ?? new List<int>())
                    .Distinct()
                    .ToList();

                if (mentionIds.Count > 0)
                {
                    if (!model.GroupId.HasValue ||
                        mentionIds.Contains(loggedInUserId) ||
                        mentionIds.Any(id => id <= 0))
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "Mentions must be other registered members of the selected group."
                        });
                    }

                    var validMentionIds = await _context.GroupMembers
                        .Where(m => m.GroupId == model.GroupId.Value &&
                                    m.UserId.HasValue &&
                                    mentionIds.Contains(m.UserId.Value) &&
                                    m.User != null &&
                                    m.User.IsActive == true)
                        .WhereLive(nowPkt)
                        .Select(m => m.UserId!.Value)
                        .Distinct()
                        .ToListAsync();

                    if (validMentionIds.Count != mentionIds.Count)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "One or more mentioned users are not active members of the selected group."
                        });
                    }
                }

                var requiredIds = (model.RequiredMemberIds ?? new List<int>()).Distinct().ToList();
                if (model.IsGroupArrival)
                {
                    if (requiredIds.Count == 0 || requiredIds.Any(id => id <= 0 || id == loggedInUserId))
                        return BadRequest(new { success = false, message = "Select at least one other registered group member who must arrive." });
                    var validRequiredIds = await _context.GroupMembers
                        .Where(m => m.GroupId == model.GroupId!.Value && m.UserId.HasValue && requiredIds.Contains(m.UserId.Value) && m.User != null && m.User.IsActive == true)
                        .WhereLive(nowPkt).Select(m => m.UserId!.Value).Distinct().ToListAsync();
                    if (validRequiredIds.Count != requiredIds.Count)
                        return BadRequest(new { success = false, message = "Every required member must be an active registered member of the selected group." });
                }

                // -------------------- task priority --------------------
                // Applies to BOTH personal and group tasks. Absent/null keeps
                // the historical default ("Medium"), so an older client that
                // never sends the field behaves exactly as before.
                if (!TaskPriorityOptions.TryNormalize(model.Priority, out var taskPriority))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Priority must be Low, Medium or High."
                    });
                }

                // -------------------- VIP auto-priority --------------------
                // A task involving someone who matches one of the creator's
                // own VIP Persons is always treated as High priority — whether
                // that person is the direct assignee, a required member of a
                // group-arrival task, or explicitly @mentioned on a plain group
                // task (the only way a specific person is named on a task that
                // has no single assignee). See Services/VipPersonMatcher.cs.
                // Every task with no VIP match keeps whatever priority was
                // requested above, unchanged.
                var vipUserIds = await VipPersonMatcher.GetVipUserIdsAsync(_context, loggedInUserId, HttpContext.RequestAborted);
                if ((assignedTo.HasValue && vipUserIds.Contains(assignedTo.Value)) ||
                    (model.IsGroupArrival && requiredIds.Any(vipUserIds.Contains)) ||
                    mentionIds.Any(vipUserIds.Contains))
                {
                    taskPriority = TaskPriorityOptions.High;
                }

                // -------------------- task visibility --------------------
                // Custom Task Privacy & Visibility Management. Absent/null
                // keeps the historical default ("Selected" + empty
                // audience = private, exactly as before this feature).
                if (!TaskVisibilityOptions.TryNormalize(model.Visibility, out var taskVisibility))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Visibility must be Everyone, MyGroups or Selected."
                    });
                }

                var visibilityUserIds = new List<int>();

                if (taskVisibility == TaskVisibilityOptions.Selected)
                {
                    visibilityUserIds = (model.VisibilityUserIds ?? new List<int>())
                        .Where(uid => uid > 0 && uid != loggedInUserId)
                        .Distinct()
                        .ToList();

                    if (visibilityUserIds.Count > 0)
                    {
                        // Creator and caller are the same person here, so the
                        // caller's own directory is the right one to validate
                        // against (unlike the edit endpoint, which validates
                        // against the task OWNER's directory instead).
                        var ownDirectory = await TaskRecipientDirectory.LoadAsync(
                            _context, loggedInUserId, HttpContext.RequestAborted);
                        var allowedVisibilityIds = ownDirectory.Contacts
                            .Select(c => c.UserId)
                            .ToHashSet();

                        if (visibilityUserIds.Any(uid => !allowedVisibilityIds.Contains(uid)))
                        {
                            return StatusCode(403, new
                            {
                                success = false,
                                message = "Selected people must be an active registered contact."
                            });
                        }
                    }
                }

                // -------------------- persist --------------------
                await using var transaction =
                    await _context.Database.BeginTransactionAsync();

                var isTimeBased = model.IsTimeBased.Value;

                var task = new Models.Task
                {
                    Title = model.Title.Trim(),
                    Description = model.Description.Trim(),

                    IsTimeBased = isTimeBased,

                    DueDate = model.DueDate,
                    DueTime = isTimeBased ? model.DueTime : null,

                    GroupId = model.GroupId,

                    Latitude = model.Latitude,
                    Longitude = model.Longitude,
                    GeofenceRadiusMeters = model.GeofenceRadiusMeters ?? 200,
                    GeofenceEnabled = model.GeofenceEnabled ?? true,

                    CreatedBy = loggedInUserId,
                    AssignedTo = assignedTo,

                    Status = "Pending",

                    Priority = taskPriority,
                    Visibility = taskVisibility,

                    IsGroupArrival = model.IsGroupArrival,
                    GroupArrivalStatus = model.IsGroupArrival ? GroupArrival.Waiting : null,
                    DestinationName = model.IsGroupArrival ? (model.DestinationName?.Trim() ?? model.Title.Trim()) : null,
                    DestinationAddress = model.IsGroupArrival ? model.DestinationAddress?.Trim() : null,

                    BuildingLatitude = model.IsGroupArrival ? model.BuildingLatitude : null,
                    BuildingLongitude = model.IsGroupArrival ? model.BuildingLongitude : null,
                    BuildingGeofenceRadiusMeters = model.IsGroupArrival
                        ? model.BuildingGeofenceRadiusMeters ?? GroupArrival.DefaultBuildingRadiusMeters
                        : GroupArrival.DefaultBuildingRadiusMeters,
                    DestinationLatitude = model.IsGroupArrival ? model.DestinationLatitude : null,
                    DestinationLongitude = model.IsGroupArrival ? model.DestinationLongitude : null,
                    DestinationGeofenceRadiusMeters = model.IsGroupArrival
                        ? model.DestinationGeofenceRadiusMeters ?? GroupArrival.DefaultDestinationRadiusMeters
                        : GroupArrival.DefaultDestinationRadiusMeters,
                    FloorLabel = model.IsGroupArrival ? model.FloorLabel?.Trim() : null,

                    CreatedAt = AppClock.Now,
                    UpdatedAt = AppClock.Now
                };

                // -------------------- recurrence series --------------------
                // Created before the task so the first occurrence can point
                // straight at its rule. Everything stays inside the same
                // transaction as the task insert.
                TaskRecurrence? series = null;

                if (isRecurring)
                {
                    series = new TaskRecurrence
                    {
                        RecurrenceType = recurrenceType,
                        DaysOfWeek = recurrenceType == TaskRecurrenceTypes.Weekly
                            ? TaskRecurrenceService.FormatDays(recurrenceDays)
                            : null,
                        DayOfMonth = recurrenceType == TaskRecurrenceTypes.Monthly
                            ? model.RecurrenceDayOfMonth
                            : null,

                        StartDate = model.DueDate!.Value,
                        NextOccurrenceDate = TaskRecurrenceService.NextDate(
                            recurrenceType,
                            recurrenceType == TaskRecurrenceTypes.Weekly
                                ? TaskRecurrenceService.FormatDays(recurrenceDays)
                                : null,
                            model.RecurrenceDayOfMonth,
                            model.DueDate!.Value,
                            AppClock.Today.AddDays(1)),

                        DueTime = isTimeBased ? model.DueTime : null,
                        IsTimeBased = isTimeBased,
                        IsActive = true,

                        GroupId = model.GroupId,
                        AssignedTo = assignedTo,
                        CreatedBy = loggedInUserId,

                        Title = task.Title,
                        Description = task.Description,
                        Latitude = task.Latitude,
                        Longitude = task.Longitude,
                        GeofenceRadiusMeters = task.GeofenceRadiusMeters,
                        GeofenceEnabled = task.GeofenceEnabled,

                        CreatedAt = AppClock.Now,
                        UpdatedAt = AppClock.Now
                    };

                    _context.TaskRecurrences.Add(series);

                    await _context.SaveChangesAsync();

                    task.RecurrenceSeriesId = series.Id;
                    task.OccurrenceDate = model.DueDate;
                }

                _context.Tasks.Add(task);

                await _context.SaveChangesAsync();

                if (taskVisibility == TaskVisibilityOptions.Selected && visibilityUserIds.Count > 0)
                {
                    _context.TaskVisibilityUsers.AddRange(visibilityUserIds.Select(uid => new TaskVisibilityUser
                    {
                        TaskId = task.Id,
                        SelectedUserId = uid,
                        AddedAt = AppClock.Now
                    }));

                    await _context.SaveChangesAsync();
                }

                if (model.IsGroupArrival)
                {
                    _context.TaskRequiredMembers.AddRange(requiredIds.Select(userId => new TaskRequiredMember { TaskId = task.Id, UserId = userId }));
                    await _context.SaveChangesAsync();
                }

                // -------------------- nearest-member assignment start ----
                // Feature 8 (spec §11.A): after the task is saved, the
                // sequential offer starts immediately — the first private
                // request + notification go to the nearest eligible member.
                // Runs inside the same transaction: if anything fails, the
                // task creation rolls back too. When no member has a fresh
                // GPS location the task is still created (unassigned) and
                // the response explains why nothing was offered.
                TaskAssignmentService.AssignmentStartResult? assignmentResult = null;
                if (isNearestAssignment)
                {
                    assignmentResult = await _taskAssignment.StartForNewTaskAsync(
                        _context, task, loggedInUserId, model.ResponseTimeoutMinutes);
                }

                var creator = await _context.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == loggedInUserId);

                var creatorName = creator == null
                    ? "A contact"
                    : $"{creator.FirstName} {creator.LastName}".Trim();

                if (task.GroupId != null && !isNearestAssignment)
                {
                    // Feature 8 (spec §1/§4): a nearest-assignment task is
                    // NEVER broadcast — the "TaskCreated" group-wide
                    // notification is skipped so only the one selected
                    // member learns about the task, via their private
                    // assignment offer.
                    var groupName = await _context.GroupsUsers
                        .Where(g => g.Id == task.GroupId.Value)
                        .Select(g => g.Name)
                        .FirstOrDefaultAsync();

                    var memberIds = await _context.GroupMembers
                        .Where(m => m.GroupId == task.GroupId.Value &&
                                    m.UserId != null &&
                                    m.UserId != loggedInUserId)
                        .WhereLive(nowPkt)
                        .Select(m => m.UserId!.Value)
                        .Distinct()
                        .ToListAsync();

                    foreach (var receiverId in memberIds)
                    {
                        QueueNotification(
                            task.Id,
                            receiverId,
                            loggedInUserId,
                            "TaskCreated",
                            $"{creatorName} created the task \"{task.Title}\"" +
                            (string.IsNullOrWhiteSpace(groupName)
                                ? "."
                                : $" in group \"{groupName}\"."));
                    }
                }
                else if (assignedTo.HasValue)
                {
                    QueueNotification(
                        task.Id,
                        assignedTo.Value,
                        loggedInUserId,
                        "TaskAssigned",
                        $"{creatorName} assigned the task \"{task.Title}\" to you.");
                }
                else if (isNearestAssignment)
                {
                    // Feature 8 (spec §1/§4): the private assignment offer
                    // notification was already queued by StartForNewTaskAsync.
                    // Do not fall through to the personal "for yourself" alert.
                }
                else
                {
                    QueueNotification(
                        task.Id,
                        loggedInUserId,
                        loggedInUserId,
                        "TaskCreated",
                        $"You created the task \"{task.Title}\" for yourself.");
                }

                foreach (var mentionedUserId in mentionIds)
                {
                    _context.TaskMentions.Add(new TaskMention
                    {
                        TaskId = task.Id,
                        MentionedUserId = mentionedUserId,
                        MentionedBy = loggedInUserId,
                        MentionedAt = AppClock.Now
                    });

                    QueueNotification(
                        task.Id,
                        mentionedUserId,
                        loggedInUserId,
                        "Mention",
                        $"{creatorName} mentioned you in task \"{task.Title}\".");
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    success = true,
                    message = "Task has been created successfully.",
                    data = new
                    {
                        id = task.Id,
                        title = task.Title,
                        description = task.Description,
                        dueDate = task.DueDate,
                        dueTime = task.DueTime,
                        isTimeBased = task.IsTimeBased,
                        latitude = task.Latitude,
                        longitude = task.Longitude,
                        geofenceRadiusMeters = task.GeofenceRadiusMeters,
                        isGroupArrival = task.IsGroupArrival,
                        destinationName = task.DestinationName,
                        geofenceEnabled = task.GeofenceEnabled,
                        groupId = task.GroupId,
                        status = task.Status,
                        priority = task.Priority,
                        priorityWeight = TaskPriorityOptions.Weight(task.Priority),
                        createdBy = task.CreatedBy,
                        assignedTo = task.AssignedTo,
                        createdAt = task.CreatedAt,
                        updatedAt = task.UpdatedAt,

                        // Recurring tasks only; null for a one-off task.
                        recurrenceSeriesId = task.RecurrenceSeriesId,
                        isRecurring = series != null,
                        recurrence = series == null ? null : new
                        {
                            seriesId = series.Id,
                            recurrenceType = series.RecurrenceType,
                            daysOfWeek = TaskRecurrenceService.ParseDays(series.DaysOfWeek),
                            dayOfMonth = series.DayOfMonth,
                            isActive = series.IsActive,
                            startDate = series.StartDate,
                            nextOccurrenceDate = series.NextOccurrenceDate,
                            dueTime = series.DueTime,
                            description = TaskRecurrenceService.Describe(
                                series.RecurrenceType, series.DaysOfWeek, series.DayOfMonth),
                            groupId = series.GroupId
                        },

                        // Nearest-member assignment outcome (Feature 8);
                        // null for every task that did not ask for it.
                        assignment = assignmentResult == null ? null : new
                        {
                            started = assignmentResult.Started,
                            message = assignmentResult.Message,
                            processId = assignmentResult.Process?.Id,
                            requestId = assignmentResult.CurrentRequest?.Id,
                            currentRecipient = assignmentResult.CurrentRequest == null ? null : new
                            {
                                userId = assignmentResult.CurrentRequest.OfferedToUserId,
                                name = assignmentResult.CurrentRecipient?.Name,
                                distanceInMeters = assignmentResult.CurrentRequest.DistanceInMeters,
                                isSimulatedLocation = assignmentResult.CurrentRequest.IsSimulatedLocation,
                                responseDeadline = assignmentResult.CurrentRequest.ResponseDeadline
                            }
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "CreateTask failed");

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }

        // ============================================================
        // PUT: api/Managment/{id}
        // Edits a task. Creator only, exactly as before.
        // ============================================================
        [HttpPut("{id}")]
        public async Task<IActionResult> UpdateTask(int id, [FromBody] UpdateTaskRequest request)
        {
            try
            {
                if (request == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Request body is required."
                    });
                }

                if (request.Title?.Trim().Length > MaxTitleLength)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Title must be {MaxTitleLength} characters or fewer."
                    });
                }

                if (string.IsNullOrWhiteSpace(request.Title))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Title is required."
                    });
                }

                if (string.IsNullOrWhiteSpace(request.Description))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Description is required."
                    });
                }

                if (request.IsTimeBased && !request.DueTime.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "DueTime is required for a time-based task."
                    });
                }

                if (!request.IsTimeBased && request.DueTime.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "DueTime must be empty for a non-time-based task."
                    });
                }

                if (request.Latitude.HasValue != request.Longitude.HasValue)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Latitude and Longitude must be supplied together."
                    });
                }

                if (request.Latitude is < -90 or > 90)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Latitude must be between -90 and 90."
                    });
                }

                if (request.Longitude is < -180 or > 180)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Longitude must be between -180 and 180."
                    });
                }

                if (request.GeofenceRadiusMeters is <= 0 or > 100000)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "GeofenceRadiusMeters must be between 1 and 100000."
                    });
                }

                if (!TryGetCurrentUserId(out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid token."
                    });
                }

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(x => x.Id == id && x.CreatedBy == currentUserId);

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found or access denied."
                    });
                }

                // -------------------- group arrival (edit-time) --------------------
                // IsGroupArrival itself is NOT editable here — converting a task
                // between a plain group task and an arrival task is a structural
                // change this endpoint does not support. Everything else about an
                // EXISTING arrival task (destination name/address, required
                // members, building point, floor label, final destination) is
                // editable, mirroring exactly what CreateTask lets the creator set.
                if (task.IsGroupArrival)
                {
                    if (request.GeofenceRadiusMeters.HasValue && request.GeofenceRadiusMeters.Value is not (100 or 200 or 500))
                    {
                        return BadRequest(new { success = false, message = "Arrival tasks require a radius of 100, 200, or 500 metres." });
                    }

                    bool buildingPointProvided = request.BuildingLatitude.HasValue || request.BuildingLongitude.HasValue;
                    bool destinationPointProvided = request.DestinationLatitude.HasValue || request.DestinationLongitude.HasValue;

                    if (buildingPointProvided && (!request.BuildingLatitude.HasValue || !request.BuildingLongitude.HasValue))
                    {
                        return BadRequest(new { success = false, message = "Building point requires both BuildingLatitude and BuildingLongitude." });
                    }

                    if (destinationPointProvided && (!request.DestinationLatitude.HasValue || !request.DestinationLongitude.HasValue))
                    {
                        return BadRequest(new { success = false, message = "Destination point requires both DestinationLatitude and DestinationLongitude." });
                    }

                    if (request.BuildingLatitude is < -90 or > 90 || request.DestinationLatitude is < -90 or > 90)
                    {
                        return BadRequest(new { success = false, message = "Latitude must be between -90 and 90." });
                    }

                    if (request.BuildingLongitude is < -180 or > 180 || request.DestinationLongitude is < -180 or > 180)
                    {
                        return BadRequest(new { success = false, message = "Longitude must be between -180 and 180." });
                    }

                    if (request.BuildingGeofenceRadiusMeters is < GroupArrival.MinStageRadiusMeters or > GroupArrival.MaxStageRadiusMeters)
                    {
                        return BadRequest(new { success = false, message = $"BuildingGeofenceRadiusMeters must be between {GroupArrival.MinStageRadiusMeters} and {GroupArrival.MaxStageRadiusMeters}." });
                    }

                    if (request.DestinationGeofenceRadiusMeters is < GroupArrival.MinStageRadiusMeters or > GroupArrival.MaxStageRadiusMeters)
                    {
                        return BadRequest(new { success = false, message = $"DestinationGeofenceRadiusMeters must be between {GroupArrival.MinStageRadiusMeters} and {GroupArrival.MaxStageRadiusMeters}." });
                    }

                    var requiredIds = (request.RequiredMemberIds ?? new List<int>()).Distinct().ToList();

                    if (requiredIds.Count == 0 || requiredIds.Any(rid => rid <= 0 || rid == currentUserId))
                    {
                        return BadRequest(new { success = false, message = "Select at least one other registered group member who must arrive." });
                    }

                    if (task.GroupId.HasValue)
                    {
                        var nowPktForValidation = AppClock.Now;
                        var validRequiredIds = await _context.GroupMembers
                            .Where(m => m.GroupId == task.GroupId.Value && m.UserId.HasValue && requiredIds.Contains(m.UserId.Value) && m.User != null && m.User.IsActive == true)
                            .WhereLive(nowPktForValidation).Select(m => m.UserId!.Value).Distinct().ToListAsync();

                        if (validRequiredIds.Count != requiredIds.Count)
                        {
                            return BadRequest(new { success = false, message = "Every required member must be an active registered member of the selected group." });
                        }
                    }

                    task.DestinationName = string.IsNullOrWhiteSpace(request.DestinationName) ? task.Title.Trim() : request.DestinationName.Trim();
                    task.DestinationAddress = request.DestinationAddress?.Trim();

                    task.BuildingLatitude = request.BuildingLatitude;
                    task.BuildingLongitude = request.BuildingLongitude;
                    task.BuildingGeofenceRadiusMeters = request.BuildingGeofenceRadiusMeters ?? GroupArrival.DefaultBuildingRadiusMeters;

                    task.DestinationLatitude = request.DestinationLatitude;
                    task.DestinationLongitude = request.DestinationLongitude;
                    task.DestinationGeofenceRadiusMeters = request.DestinationGeofenceRadiusMeters ?? GroupArrival.DefaultDestinationRadiusMeters;

                    task.FloorLabel = request.FloorLabel?.Trim();

                    var existingRequired = await _context.TaskRequiredMembers.Where(m => m.TaskId == task.Id).ToListAsync();
                    var existingIds = existingRequired.Select(m => m.UserId).ToHashSet();
                    var newIdsSet = requiredIds.ToHashSet();

                    if (!existingIds.SetEquals(newIdsSet))
                    {
                        _context.TaskRequiredMembers.RemoveRange(existingRequired.Where(m => !newIdsSet.Contains(m.UserId)));

                        foreach (var newId in newIdsSet.Except(existingIds))
                        {
                            _context.TaskRequiredMembers.Add(new TaskRequiredMember { TaskId = task.Id, UserId = newId });
                        }

                        // The roster changed — restart the arrival cycle cleanly
                        // for whoever remains, the same "everyone starts fresh"
                        // semantics as the existing reset-arrival action, since
                        // old progress may no longer make sense against a
                        // different set of required people.
                        foreach (var keep in existingRequired.Where(m => newIdsSet.Contains(m.UserId)))
                        {
                            keep.HasArrived = false;
                            keep.LeftLocation = false;
                            keep.ArrivedAt = null;
                            keep.LastLatitude = null;
                            keep.LastLongitude = null;
                            keep.LastAccuracyMeters = null;
                            keep.LastLocationAt = null;
                            keep.LastDistanceMeters = null;
                            keep.HasReachedBuilding = false;
                            keep.BuildingReachedAt = null;
                            keep.HasReachedDestination = false;
                            keep.DestinationArrivedAt = null;
                            keep.DestinationConsecutiveInsideCount = 0;
                            keep.LastAltitudeMeters = null;
                            keep.LastAltitudeAccuracyMeters = null;
                        }

                        task.ArrivalNotified = false;
                        task.ArrivalNotifiedAt = null;
                        task.DestinationArrivalNotified = false;
                        task.DestinationArrivalNotifiedAt = null;
                        task.BuildingAltitudeMeters = null;
                        task.GroupArrivalStatus = GroupArrival.Waiting;
                    }
                }

                // Feature 8 (spec §12.16/§12.20): remember what the task
                // looked like before this edit. If the destination moved or
                // someone was assigned manually, an in-progress nearest-
                // member assignment must be cancelled after the save — the
                // offers were computed against the OLD place/assignment.
                decimal? originalLatitude = task.Latitude;
                decimal? originalLongitude = task.Longitude;
                int? originalAssignedTo = task.AssignedTo;

                // -------- task priority (personal AND group tasks) --------
                // null => the client did not send the field: keep whatever is
                // stored, so an older Edit screen never resets it to Medium.
                var updatedPriority = task.Priority;

                if (request.Priority != null &&
                    !TaskPriorityOptions.TryNormalize(request.Priority, out updatedPriority))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Priority must be Low, Medium or High."
                    });
                }

                task.Priority = updatedPriority;

                task.Title = request.Title.Trim();
                task.Description = request.Description.Trim();
                task.DueDate = request.DueDate ?? task.DueDate;

                task.IsTimeBased = request.IsTimeBased;

                task.Latitude = request.Latitude;
                task.Longitude = request.Longitude;

                // A task with no place can no longer have a geofence.
                if (request.Latitude == null || request.Longitude == null)
                {
                    task.GeofenceEnabled = false;
                }

                if (request.GeofenceRadiusMeters.HasValue)
                {
                    task.GeofenceRadiusMeters = request.GeofenceRadiusMeters.Value;
                }

                if (request.GeofenceEnabled.HasValue)
                {
                    task.GeofenceEnabled = request.GeofenceEnabled.Value;
                }

                task.DueTime = request.IsTimeBased ? request.DueTime : null;

                task.UpdatedAt = AppClock.Now;

                // ================= RECURRENCE =================
                // Editing a task never GENERATES an occurrence. It only
                // changes the rule and the template that future occurrences
                // are built from — completed history stays untouched.
                var requestedRecurrence = request.RecurrenceType == null
                    ? null
                    : TaskRecurrenceService.NormaliseType(request.RecurrenceType);

                if (request.RecurrenceType != null && requestedRecurrence == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "RecurrenceType must be Daily, Weekly, Monthly, or empty to stop repeating."
                    });
                }

                var series = task.RecurrenceSeriesId.HasValue
                    ? await _context.TaskRecurrences
                        .FirstOrDefaultAsync(s => s.Id == task.RecurrenceSeriesId.Value)
                    : null;

                if (requestedRecurrence != null)
                {
                    if (requestedRecurrence.Length == 0)
                    {
                        // The edit screen's "Does not repeat" means STOP the
                        // series: no further occurrences, history preserved.
                        if (series != null && series.IsActive)
                        {
                            series.IsActive = false;
                            series.StoppedAt = AppClock.Now;
                            series.StoppedBy = currentUserId;
                            series.NextOccurrenceDate = null;
                            series.UpdatedAt = AppClock.Now;
                        }
                    }
                    else
                    {
                        if (task.IsGroupArrival)
                        {
                            return BadRequest(new
                            {
                                success = false,
                                message = "Arrival tasks cannot repeat."
                            });
                        }

                        var updatedDays = (request.RecurrenceDaysOfWeek ?? new List<int>())
                            .Distinct()
                            .OrderBy(day => day)
                            .ToList();

                        var ruleError = TaskRecurrenceService.ValidateRule(
                            requestedRecurrence, updatedDays, request.RecurrenceDayOfMonth);

                        if (ruleError != null)
                        {
                            return BadRequest(new { success = false, message = ruleError });
                        }

                        if (series == null)
                        {
                            // This task was created as a one-off and is being
                            // turned into a series now. It becomes occurrence 1.
                            series = new TaskRecurrence
                            {
                                StartDate = task.DueDate ?? AppClock.Today,
                                CreatedAt = AppClock.Now,
                                CreatedBy = currentUserId,
                                GroupId = task.GroupId,
                                AssignedTo = task.AssignedTo,
                                Title = task.Title,
                                Description = task.Description
                            };

                            _context.TaskRecurrences.Add(series);

                            task.RecurrenceSeries = series;
                            task.OccurrenceDate ??= task.DueDate;
                        }

                        series.RecurrenceType = requestedRecurrence;
                        series.DaysOfWeek = requestedRecurrence == TaskRecurrenceTypes.Weekly
                            ? TaskRecurrenceService.FormatDays(updatedDays)
                            : null;
                        series.DayOfMonth = requestedRecurrence == TaskRecurrenceTypes.Monthly
                            ? request.RecurrenceDayOfMonth
                            : null;
                        series.IsActive = true;
                        series.StoppedAt = null;
                        series.StoppedBy = null;
                        series.UpdatedAt = AppClock.Now;

                        // Future occurrences follow the NEW rule. The date is
                        // recalculated from the newest occurrence in the
                        // series, never from a fixed offset.
                        var latestOccurrence = task.OccurrenceDate ?? task.DueDate;

                        if (series.Id != 0)
                        {
                            var storedLatest = await _context.Tasks
                                .Where(t => t.RecurrenceSeriesId == series.Id)
                                .OrderByDescending(t => t.OccurrenceDate)
                                .Select(t => t.OccurrenceDate)
                                .FirstOrDefaultAsync();

                            if (storedLatest.HasValue &&
                                (!latestOccurrence.HasValue || storedLatest.Value > latestOccurrence.Value))
                            {
                                latestOccurrence = storedLatest;
                            }
                        }

                        series.NextOccurrenceDate = TaskRecurrenceService.NextDate(
                            series.RecurrenceType,
                            series.DaysOfWeek,
                            series.DayOfMonth,
                            latestOccurrence ?? AppClock.Today,
                            AppClock.Today.AddDays(1));
                    }
                }

                // Keep the template in step with what the user just typed, so
                // the NEXT occurrence carries the edited title, description,
                // time and place. Already generated occurrences are untouched.
                if (series != null)
                {
                    series.Title = task.Title;
                    series.Description = task.Description;
                    series.IsTimeBased = task.IsTimeBased;
                    series.DueTime = task.IsTimeBased ? task.DueTime : null;
                    series.Latitude = task.Latitude;
                    series.Longitude = task.Longitude;
                    series.GeofenceRadiusMeters = task.GeofenceRadiusMeters;
                    series.GeofenceEnabled = task.GeofenceEnabled;
                    series.UpdatedAt = AppClock.Now;
                }

                var editor = await _context.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == currentUserId);

                var editorName = editor == null
                    ? "A contact"
                    : $"{editor.FirstName} {editor.LastName}".Trim();

                var nowPkt = AppClock.Now;

                var updateReceivers = new List<int>();

                if (task.GroupId != null)
                {
                    updateReceivers = await _context.GroupMembers
                        .Where(m => m.GroupId == task.GroupId.Value &&
                                    m.UserId != null &&
                                    m.UserId != currentUserId)
                        .WhereLive(nowPkt)
                        .Select(m => m.UserId!.Value)
                        .Distinct()
                        .ToListAsync();
                }
                else if (task.AssignedTo != null && task.AssignedTo != currentUserId)
                {
                    updateReceivers.Add(task.AssignedTo.Value);
                }

                foreach (var receiverId in updateReceivers)
                {
                    QueueNotification(
                        task.Id,
                        receiverId,
                        currentUserId,
                        "TaskUpdated",
                        $"{editorName} updated the task \"{task.Title}\".");
                }

                await _context.SaveChangesAsync();

                // Feature 8: an active nearest-member assignment becomes
                // invalid the moment the destination changes (offers carry
                // distances to the old place) or the task gets a manual
                // assignee (the sequential flow must not keep offering it).
                bool destinationChanged = task.Latitude != originalLatitude ||
                                          task.Longitude != originalLongitude;
                bool manuallyAssigned = task.AssignedTo != null &&
                                        task.AssignedTo != originalAssignedTo;
                if (destinationChanged || manuallyAssigned)
                {
                    await _taskAssignment.CancelActiveForTaskAsync(
                        _context,
                        task.Id,
                        destinationChanged
                            ? "Task destination changed during assignment"
                            : "Task was assigned manually during the assignment process");
                }

                List<int>? requiredMemberIdsForResponse = task.IsGroupArrival
                    ? await _context.TaskRequiredMembers.Where(m => m.TaskId == task.Id).Select(m => m.UserId).ToListAsync()
                    : null;

                return Ok(new
                {
                    success = true,
                    message = "Task updated successfully.",
                    data = new
                    {
                        id = task.Id,
                        title = task.Title,
                        description = task.Description,
                        dueDate = task.DueDate,
                        dueTime = task.DueTime,
                        isTimeBased = task.IsTimeBased,
                        groupId = task.GroupId,
                        status = task.Status,
                        priority = task.Priority,
                        priorityWeight = TaskPriorityOptions.Weight(task.Priority),
                        createdBy = task.CreatedBy,
                        assignedTo = task.AssignedTo,
                        updatedAt = task.UpdatedAt,

                        isGroupArrival = task.IsGroupArrival,
                        destinationName = task.DestinationName,
                        destinationAddress = task.DestinationAddress,
                        requiredMemberIds = requiredMemberIdsForResponse,
                        buildingLatitude = task.BuildingLatitude,
                        buildingLongitude = task.BuildingLongitude,
                        buildingGeofenceRadiusMeters = task.BuildingGeofenceRadiusMeters,
                        destinationLatitude = task.DestinationLatitude,
                        destinationLongitude = task.DestinationLongitude,
                        destinationGeofenceRadiusMeters = task.DestinationGeofenceRadiusMeters,
                        floorLabel = task.FloorLabel,

                        recurrenceSeriesId = task.RecurrenceSeriesId,
                        isRecurring = series != null,
                        recurrence = series == null ? null : new
                        {
                            seriesId = series.Id,
                            recurrenceType = series.RecurrenceType,
                            daysOfWeek = TaskRecurrenceService.ParseDays(series.DaysOfWeek),
                            dayOfMonth = series.DayOfMonth,
                            isActive = series.IsActive,
                            startDate = series.StartDate,
                            nextOccurrenceDate = series.NextOccurrenceDate,
                            dueTime = series.DueTime,
                            description = TaskRecurrenceService.Describe(
                                series.RecurrenceType, series.DaysOfWeek, series.DayOfMonth),
                            groupId = series.GroupId
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "UpdateTask failed for task {TaskId}", id);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }


        // ############################################################
        // ##  GROUPS                                                 ##
        // ############################################################

        // ============================================================
        // POST: api/Managment/group
        // Creates a group. Unchanged apart from a live-capacity note
        // and logging; the 10-member limit counts the creator too.
        // ============================================================
        [HttpPost("group")]
        public async Task<IActionResult> CreateGroup([FromBody] CreateGroupRequest request)
        {
            if (request == null)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Request body is required."
                });
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Group name is required."
                });
            }

            if (!TryGetCurrentUserId(out int currentUserId))
            {
                return Unauthorized(new
                {
                    success = false,
                    message = "Invalid token."
                });
            }

            int requestedMembers = 1
                + (request.MemberUserIds?.Distinct()
                    .Count(id => id != currentUserId) ?? 0)
                + (request.ExternalMembers?
                    .Count(e => e != null && !string.IsNullOrWhiteSpace(e.Name)) ?? 0);

            if (requestedMembers > MaxGroupMembers)
            {
                return BadRequest(new
                {
                    success = false,
                    code = "GROUP_LIMIT_EXCEEDED",
                    message = "A group can have a maximum of 10 members, including you."
                });
            }

            await using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                var group = new GroupsUser
                {
                    Name = request.Name.Trim(),
                    CreatedBy = currentUserId,
                    CreatedAt = AppClock.Now
                };

                _context.GroupsUsers.Add(group);

                await _context.SaveChangesAsync();

                // The creator is always the Admin member.
                _context.GroupMembers.Add(new GroupMember
                {
                    GroupId = group.Id,
                    UserId = currentUserId,
                    Role = "Admin",
                    AddedAt = AppClock.Now,
                    IsTemporary = false,
                    AddedBy = currentUserId
                });

                if (request.MemberUserIds != null && request.MemberUserIds.Any())
                {
                    foreach (var memberId in request.MemberUserIds.Distinct())
                    {
                        if (memberId == currentUserId)
                        {
                            continue;
                        }

                        bool userExists = await _context.Users
                            .AnyAsync(x => x.Id == memberId && x.IsActive == true);

                        if (!userExists)
                        {
                            continue;
                        }

                        bool alreadyMember = await _context.GroupMembers
                            .AnyAsync(x => x.GroupId == group.Id && x.UserId == memberId);

                        if (alreadyMember)
                        {
                            continue;
                        }

                        _context.GroupMembers.Add(new GroupMember
                        {
                            GroupId = group.Id,
                            UserId = memberId,
                            Role = "Member",
                            AddedAt = AppClock.Now,
                            IsTemporary = false,
                            AddedBy = currentUserId
                        });
                    }
                }

                if (request.ExternalMembers != null && request.ExternalMembers.Any())
                {
                    foreach (var member in request.ExternalMembers)
                    {
                        if (member == null || string.IsNullOrWhiteSpace(member.Name))
                        {
                            continue;
                        }

                        _context.GroupMembers.Add(new GroupMember
                        {
                            GroupId = group.Id,
                            UserId = null,
                            Name = member.Name.Trim(),
                            Phone = string.IsNullOrWhiteSpace(member.Phone)
                                ? null
                                : member.Phone.Trim(),
                            Role = "Member",
                            AddedAt = AppClock.Now,
                            IsTemporary = false,
                            AddedBy = currentUserId
                        });
                    }
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    success = true,
                    message = "Group created successfully.",
                    data = new
                    {
                        groupId = group.Id,
                        groupName = group.Name,
                        createdBy = group.CreatedBy,
                        createdAt = group.CreatedAt
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "CreateGroup failed");

                await transaction.RollbackAsync();

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }


        // ############################################################
        // ##  FORWARDING                                             ##
        // ############################################################

        // ============================================================
        // POST: api/Managment/{taskId}/forward
        //
        // FIXED: the target list is now authorised.
        //   * group task  -> only LIVE members of that group
        //   * personal    -> only the caller's accepted contacts
        // Previously any existing active user ID was accepted, so a
        // client could push a task into an arbitrary account.
        //
        // The delivery audit rows are unchanged: for each recipient
        // this writes the (original, recipient) pair AND the
        // (copy, recipient) pair, which the done/ignore/forward-status
        // logic depends on. Do not "simplify" that away.
        // ============================================================
        [HttpPost("{taskId}/forward")]
        public async Task<IActionResult> ForwardTask(int taskId, [FromBody] ForwardTaskRequest request)
        {
            try
            {
                if (request == null ||
                    request.ToUserIds == null ||
                    request.ToUserIds.Count == 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Please select at least one user."
                    });
                }

                if (!TryGetCurrentUserId(out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid token."
                    });
                }

                var nowPkt = AppClock.Now;

                // Caller must be able to see the task at all.
                var accessibleGroups = AccessibleGroupIds(currentUserId, nowPkt);

                var task = await _context.Tasks
                    .FirstOrDefaultAsync(x =>
                        x.Id == taskId &&
                        (x.CreatedBy == currentUserId ||
                         x.AssignedTo == currentUserId ||
                         (x.GroupId != null && accessibleGroups.Contains(x.GroupId.Value))));

                if (task == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found or access denied."
                    });
                }

                if (string.Equals(task.Status, "Done", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(task.Status, "Completed", StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Completed tasks cannot be forwarded."
                    });
                }

                // ---- AUTHORISATION: who may receive this? ----
                var allowed = await AllowedRecipientIdsAsync(
                    currentUserId, task.GroupId, HttpContext.RequestAborted);

                var requested = request.ToUserIds
                    .Where(id => id > 0 && id != currentUserId)
                    .Distinct()
                    .ToList();

                if (requested.Count == 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Please select at least one recipient other than yourself."
                    });
                }

                var unauthorised = requested.Where(id => !allowed.Contains(id)).ToList();

                if (unauthorised.Count > 0)
                {
                    return StatusCode(403, new
                    {
                        success = false,
                        message = task.GroupId != null
                            ? "One or more recipients are not active members of this group."
                            : "One or more recipients are not in your contact list.",
                        invalidUserIds = unauthorised
                    });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync();

                try
                {
                    int forwardedCount = 0;
                    var forwardedAt = AppClock.Now;

                    // VIP auto-priority (see Services/VipPersonMatcher.cs):
                    // a forwarded copy going to someone who matches one of the
                    // forwarder's own VIP persons is always High priority.
                    var vipUserIds = await VipPersonMatcher.GetVipUserIdsAsync(_context, currentUserId, HttpContext.RequestAborted);

                    foreach (int userId in requested)
                    {
                        bool userActive = await _context.Users
                            .AnyAsync(x => x.Id == userId && x.IsActive == true);

                        if (!userActive)
                        {
                            continue;
                        }

                        bool alreadyForwarded = await _context.ForwardedTasks
                            .AnyAsync(x => x.OriginalTaskId == taskId && x.ForwardedTo == userId);

                        if (alreadyForwarded)
                        {
                            continue;
                        }

                        var copy = new Models.Task
                        {
                            Title = task.Title,
                            Description = task.Description,
                            IsTimeBased = task.IsTimeBased,
                            DueDate = task.DueDate,
                            DueTime = task.DueTime,
                            GroupId = null,
                            CreatedBy = userId,
                            AssignedTo = userId,
                            Status = "Pending",
                            Priority = vipUserIds.Contains(userId) ? TaskPriorityOptions.High : TaskPriorityOptions.Medium,
                            CreatedAt = forwardedAt,
                            UpdatedAt = forwardedAt,
                            Latitude = task.Latitude,
                            Longitude = task.Longitude,
                            GeofenceRadiusMeters = task.GeofenceRadiusMeters,
                            GeofenceEnabled = task.GeofenceEnabled
                        };

                        _context.Tasks.Add(copy);
                        await _context.SaveChangesAsync();

                        // Pair 1: original task -> recipient.
                        _context.ForwardedTasks.Add(new ForwardedTask
                        {
                            OriginalTaskId = taskId,
                            ForwardedBy = currentUserId,
                            ForwardedTo = userId,
                            ForwardedAt = forwardedAt
                        });

                        // Pair 2: the copy -> recipient. The done / ignore /
                        // forward-status queries walk these pairs, so both
                        // rows are required.
                        _context.ForwardedTasks.Add(new ForwardedTask
                        {
                            OriginalTaskId = copy.Id,
                            ForwardedBy = currentUserId,
                            ForwardedTo = userId,
                            ForwardedAt = forwardedAt
                        });

                        QueueNotification(
                            copy.Id,
                            userId,
                            currentUserId,
                            "TaskForwarded",
                            $"A task \"{task.Title}\" has been forwarded to you.");

                        forwardedCount++;
                    }

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    return Ok(new
                    {
                        success = true,
                        message = $"{forwardedCount} task(s) forwarded successfully.",
                        data = new { forwardedCount }
                    });
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "ForwardTask failed for task {TaskId}", taskId);

                    await transaction.RollbackAsync();

                    return StatusCode(500, new
                    {
                        success = false,
                        message = "The request could not be completed. Please try again."
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "ForwardTask failed for task {TaskId}", taskId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }

        // ============================================================
        // GET: api/Managment/{taskId}/forward-status
        // Per-recipient delivery state for the caller's forwards.
        // ============================================================
        [HttpGet("{taskId}/forward-status")]
        public async Task<IActionResult> GetForwardStatus(int taskId)
        {
            try
            {
                if (!TryGetCurrentUserId(out int currentUserId))
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "Invalid or expired token."
                    });
                }

                var nowPkt = AppClock.Now;
                var accessibleGroups = AccessibleGroupIds(currentUserId, nowPkt);

                bool canAccessTask = await _context.Tasks
                    .AnyAsync(t =>
                        t.Id == taskId &&
                        (t.CreatedBy == currentUserId ||
                         t.AssignedTo == currentUserId ||
                         (t.GroupId != null && accessibleGroups.Contains(t.GroupId.Value))));

                if (!canAccessTask)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found or access denied."
                    });
                }

                var auditRows = await _context.ForwardedTasks
                    .Where(f => f.OriginalTaskId == taskId && f.ForwardedBy == currentUserId)
                    .OrderBy(f => f.Id)
                    .ToListAsync();

                var recipients = new List<object>();

                foreach (var audit in auditRows)
                {
                    // Find the delivery row for this recipient (the copy pair).
                    var delivery = await (
                        from d in _context.ForwardedTasks
                        join copyTask in _context.Tasks
                            on d.OriginalTaskId equals copyTask.Id
                        where d.ForwardedBy == currentUserId
                            && d.ForwardedTo == audit.ForwardedTo
                            && d.Id > audit.Id
                            && copyTask.CreatedBy == audit.ForwardedTo
                            && copyTask.AssignedTo == audit.ForwardedTo
                        orderby d.Id
                        select d)
                        .FirstOrDefaultAsync();

                    Models.Task? copy = null;

                    if (delivery != null)
                    {
                        copy = await _context.Tasks
                            .FirstOrDefaultAsync(t => t.Id == delivery.OriginalTaskId);
                    }

                    var receiver = await _context.Users.AsNoTracking()
                        .FirstOrDefaultAsync(u => u.Id == audit.ForwardedTo);

                    var receiverName = receiver != null
                        ? $"{receiver.FirstName} {receiver.LastName}".Trim()
                        : "Unknown";

                    var status = copy?.Status ?? "Pending";

                    recipients.Add(new
                    {
                        userId = audit.ForwardedTo,
                        name = string.IsNullOrWhiteSpace(receiverName) ? "User" : receiverName,
                        forwardedAt = audit.ForwardedAt,
                        status,
                        copyTaskId = copy?.Id,
                        isIgnored = status == "Ignored",
                        isDone = status == "Done",
                        isPending = status != "Ignored" && status != "Done"
                    });
                }

                return Ok(new
                {
                    success = true,
                    message = "Forward status loaded successfully.",
                    data = recipients
                });
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "GetForwardStatus failed for task {TaskId}", taskId);

                return StatusCode(500, new
                {
                    success = false,
                    message = "The request could not be completed. Please try again."
                });
            }
        }
    }

    // ############################################################
    // ##  REQUEST / RESPONSE DTOs                                ##
    // ############################################################

    public class AddGroupMemberDto
    {
        public int? UserId { get; set; }

        [StringLength(150)]
        public string Name { get; set; } = "";

        [StringLength(20)]
        public string Phone { get; set; } = "";
    }

    // Body of POST api/Managment/{groupId}/members/temporary.
    // UserId is optional: omit it for an external guest (Phone is then
    // mandatory), or send it to invite a registered app user for 24h.
    // Length limits mirror TemporaryMembers.NameMaxLength / PhoneMaxLength;
    // the action re-validates them so one bad DTO can't bypass the rules.
    public class AddTemporaryGroupMemberDto
    {
        public int? UserId { get; set; }

        [StringLength(150)]
        public string Name { get; set; } = "";

        [StringLength(20)]
        public string Phone { get; set; } = "";
    }

    public class CreateTaskDto
    {
        [StringLength(300)]
        public string Title { get; set; } = "";

        public string Description { get; set; } = "";

        // Task priority (personal AND group tasks): Low | Medium | High.
        // Omitted / null => "Medium", so every existing client keeps the
        // exact request body it sends today.
        public string? Priority { get; set; }

        public DateOnly? DueDate { get; set; }

        public TimeOnly? DueTime { get; set; }

        public bool? IsTimeBased { get; set; }

        public int? GroupId { get; set; }

        public int? AssignedTo { get; set; }

        [MaxLength(100)]
        public List<int>? MentionedUserIds { get; set; } = new();

        public decimal? Latitude { get; set; }

        public decimal? Longitude { get; set; }

        public int? GeofenceRadiusMeters { get; set; }

        public bool? GeofenceEnabled { get; set; }

        public bool IsGroupArrival { get; set; }

        [MaxLength(100)]
        public List<int>? RequiredMemberIds { get; set; }

        public string? DestinationName { get; set; }

        public string? DestinationAddress { get; set; }

        // -------------------- group arrival: building / floor / destination stages ----
        // All optional, create-only (mirrors DestinationName/DestinationAddress
        // above), and only applied when IsGroupArrival is true. Omitted =>
        // stages 2-4 are inert for this task, exactly like every arrival
        // task created before this feature existed.
        public decimal? BuildingLatitude { get; set; }

        public decimal? BuildingLongitude { get; set; }

        public int? BuildingGeofenceRadiusMeters { get; set; }

        public decimal? DestinationLatitude { get; set; }

        public decimal? DestinationLongitude { get; set; }

        public int? DestinationGeofenceRadiusMeters { get; set; }

        [MaxLength(100)]
        public string? FloorLabel { get; set; }

        // -------------------- recurrence (all optional) --------------------
        // Omitted / null / "None" => the task does not repeat, which is the
        // behaviour every existing caller already gets.
        public string? RecurrenceType { get; set; }

        // ISO weekdays, 1 = Monday ... 7 = Sunday. Used by Weekly only.
        [MaxLength(7)]
        public List<int>? RecurrenceDaysOfWeek { get; set; }

        // 1..31. Used by Monthly only; shorter months clamp to their last day.
        public int? RecurrenceDayOfMonth { get; set; }

        // -------------------- nearest-member assignment (Feature 8) ----
        // "manual" (default) keeps existing behaviour; "nearest" starts
        // the sequential nearest-member offer flow right after creation.
        public string? AssignmentMethod { get; set; }

        // Optional response window override in minutes; clamped by
        // TaskAssignmentService.ResolveTimeoutMinutes.
        public int? ResponseTimeoutMinutes { get; set; }

        // -------------------- task visibility (all optional) ----------
        // Custom Task Privacy & Visibility Management. Omitted / null =>
        // "Selected" with an empty audience, i.e. today's exact behaviour
        // (private to creator/assignee/group) — every existing client
        // that never sends this field is unaffected.
        public string? Visibility { get; set; }

        // Only read when Visibility == "Selected". Validated against the
        // creating user's own contact directory (they are both owner and
        // caller here, so there is no ambiguity about whose contacts).
        [MaxLength(100)]
        public List<int>? VisibilityUserIds { get; set; }
    }

    public class CreateGroupRequest
    {
        [StringLength(150)]
        public string Name { get; set; } = "";

        [MaxLength(100)]
        public List<int> MemberUserIds { get; set; } = new();

        public List<ExternalMemberDto> ExternalMembers { get; set; } = new();
    }

    public class ExternalMemberDto
    {
        [StringLength(150)]
        public string Name { get; set; } = "";

        [StringLength(20)]
        public string Phone { get; set; } = "";
    }

    public class UpdateGroupMemberDto
    {
        [Required, StringLength(150)]
        public string Name { get; set; } = "";

        [StringLength(20)]
        public string? Phone { get; set; }
    }

    public class UpdateTaskRequest
    {
        [StringLength(300)]
        public string Title { get; set; } = "";

        public string Description { get; set; } = "";

        // Low | Medium | High. null  => leave the stored priority untouched
        // (an older client that does not know the field can never reset it).
        public string? Priority { get; set; }

        public DateOnly? DueDate { get; set; }

        public TimeOnly? DueTime { get; set; }

        public bool IsTimeBased { get; set; }

        public decimal? Latitude { get; set; }

        public decimal? Longitude { get; set; }

        public int? GeofenceRadiusMeters { get; set; }

        public bool? GeofenceEnabled { get; set; }

        // -------------------- recurrence (all optional) --------------------
        // null  => leave the recurrence rule exactly as it is (every
        //          existing client keeps its current behaviour)
        // ""    => stop the series (history is kept, see StopRecurrence)
        // Daily/Weekly/Monthly => apply the new rule to FUTURE occurrences
        public string? RecurrenceType { get; set; }

        [MaxLength(7)]
        public List<int>? RecurrenceDaysOfWeek { get; set; }

        public int? RecurrenceDayOfMonth { get; set; }

        // -------------------- group arrival (only applied when the task IS
        // already an arrival task — IsGroupArrival itself is not editable
        // here) --------------------
        public string? DestinationName { get; set; }

        public string? DestinationAddress { get; set; }

        [MaxLength(100)]
        public List<int>? RequiredMemberIds { get; set; }

        public decimal? BuildingLatitude { get; set; }

        public decimal? BuildingLongitude { get; set; }

        public int? BuildingGeofenceRadiusMeters { get; set; }

        public decimal? DestinationLatitude { get; set; }

        public decimal? DestinationLongitude { get; set; }

        public int? DestinationGeofenceRadiusMeters { get; set; }

        [StringLength(100)]
        public string? FloorLabel { get; set; }
    }

    public class ForwardTaskRequest
    {
        [MaxLength(100)]
        public List<int> ToUserIds { get; set; } = new();
    }
}

































































































//using TODOLISTAPI.Services;
//using System.ComponentModel.DataAnnotations;
//using Microsoft.AspNetCore.Authorization;
//using Microsoft.AspNetCore.Mvc;
//using Microsoft.EntityFrameworkCore;
//using System.Security.Claims;
//using TODOLISTAPI.Models;

//namespace TODOLISTAPI.Controllers
//{
//    [Route("api/[controller]")]
//    [ApiController]
//    [Authorize]
//    public class ManagmentController : ControllerBase
//    {
//        private readonly TodoSmartAlertsContext _context;

//        public ManagmentController(TodoSmartAlertsContext context)
//        {
//            _context = context;
//        }

//        private bool TryGetCurrentUserId(out int userId)
//        {
//            userId = 0;

//            var userIdClaim = User.FindFirst("UserId")?.Value;

//            if (string.IsNullOrWhiteSpace(userIdClaim))
//            {
//                userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
//            }

//            return int.TryParse(userIdClaim, out userId);
//        }
//        [HttpPost("{groupId}/members")]
//        public async Task<IActionResult> AddMember(int groupId, [FromBody] AddGroupMemberDto model)
//        {
//            try
//            {
//                if (!TryGetCurrentUserId(out int loggedInUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                if (model == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request body is required."
//                    });
//                }

//                if (string.IsNullOrWhiteSpace(model.Name))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Member name is required."
//                    });
//                }

//                if (!model.UserId.HasValue && string.IsNullOrWhiteSpace(model.Phone))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Phone number is required."
//                    });
//                }

//                var group = await _context.GroupsUsers
//                    .FirstOrDefaultAsync(g => g.Id == groupId);

//                if (group == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Group not found."
//                    });
//                }

//                bool canAddMembers = group.CreatedBy == loggedInUserId ||
//                    await _context.GroupMembers.AnyAsync(x =>
//                        x.GroupId == groupId &&
//                        x.UserId == loggedInUserId);

//                if (!canAddMembers)
//                {
//                    return Forbid();
//                }

//                const int MaxGroupMembers = 10;

//                int currentMemberCount = await _context.GroupMembers
//                    .CountAsync(x => x.GroupId == groupId);

//                if (currentMemberCount >= MaxGroupMembers)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        code = "GROUP_FULL",
//                        message = "This group already has the maximum of 10 members."
//                    });
//                }

//                string phone = model.Phone?.Trim() ?? "";

//                bool phoneExists = await _context.GroupMembers
//                    .AnyAsync(x =>
//                        x.GroupId == groupId &&
//                        x.Phone == phone);

//                if (phoneExists)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "This phone number already exists in the selected group."
//                    });
//                }

//                if (model.UserId.HasValue)
//                {
//                    var selectedUser = await _context.Users
//                        .FirstOrDefaultAsync(x => x.Id == model.UserId.Value && x.IsActive == true);

//                    if (selectedUser == null)
//                    {
//                        return BadRequest(new
//                        {
//                            success = false,
//                            message = "Selected user does not exist."
//                        });
//                    }

//                    model.Name = $"{selectedUser.FirstName} {selectedUser.LastName}".Trim();
//                    phone = selectedUser.PhoneNumber ?? phone;
//                    bool alreadyMember = await _context.GroupMembers
//                        .AnyAsync(x =>
//                            x.GroupId == groupId &&
//                            x.UserId == model.UserId.Value);

//                    if (alreadyMember)
//                    {
//                        return BadRequest(new
//                        {
//                            success = false,
//                            message = "This user is already a member of the group."
//                        });
//                    }
//                }

//                var member = new GroupMember
//                {
//                    GroupId = groupId,
//                    UserId = model.UserId,
//                    Name = model.Name.Trim(),
//                    Phone = phone,
//                    Role = "Member",
//                    AddedAt = AppClock.Now
//                };

//                _context.GroupMembers.Add(member);

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Member added successfully.",
//                    data = new
//                    {
//                        id = member.Id,
//                        groupId = member.GroupId,
//                        userId = member.UserId,
//                        name = member.Name,
//                        phone = member.Phone,
//                        role = member.Role,
//                        isRegistered = member.UserId != null
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }

//        [HttpGet("task-recipients")]
//        public async Task<IActionResult> GetTaskRecipients(CancellationToken cancellationToken)
//        {
//            if (!TryGetCurrentUserId(out int userId)) return Unauthorized();
//            var directory = await TaskRecipientDirectory.LoadAsync(_context, userId, cancellationToken);
//            return Ok(new
//            {
//                success = true,
//                data = new
//                {
//                    currentUserId = userId,
//                    contacts = directory.Contacts,
//                    groups = directory.Groups
//                }
//            });
//        }

//        [HttpPost("task")]
//        public async Task<IActionResult> CreateTask([FromBody] CreateTaskDto model)
//        {
//            try
//            {
//                if (model == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request body is required."
//                    });
//                }

//                if (model.Title?.Trim().Length > 300)
//                    return BadRequest(new { success = false, message = "Title must be 300 characters or fewer." });
//                if (string.IsNullOrWhiteSpace(model.Title))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Title is required."
//                    });
//                }

//                if (string.IsNullOrWhiteSpace(model.Description))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Description is required."
//                    });
//                }

//                if (!model.IsTimeBased.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Select either a time-based or non-time-based schedule."
//                    });
//                }

//                if (!model.DueDate.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "DueDate is required for a new task."
//                    });
//                }

//                if (model.IsTimeBased.Value && !model.DueTime.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "DueTime is required for a time-based task."
//                    });
//                }

//                if (!model.IsTimeBased.Value && model.DueTime.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "DueTime must be empty for a non-time-based task."
//                    });
//                }

//                if (model.Latitude.HasValue != model.Longitude.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Latitude and Longitude must be supplied together."
//                    });
//                }

//                if (model.Latitude is < -90 or > 90)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Latitude must be between -90 and 90."
//                    });
//                }

//                if (model.Longitude is < -180 or > 180)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Longitude must be between -180 and 180."
//                    });
//                }

//                if (model.GeofenceRadiusMeters is <= 0 or > 100000)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "GeofenceRadiusMeters must be between 1 and 100000."
//                    });
//                }

//                if (!TryGetCurrentUserId(out int loggedInUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                if (model.GroupId.HasValue && model.AssignedTo.HasValue)
//                    return BadRequest(new { success = false, message = "Select either one contact or one group, not both." });
//                if (model.AssignedTo is <= 0)
//                    return BadRequest(new { success = false, message = "AssignedTo must be a valid user ID." });
//                int? assignedTo = model.AssignedTo == loggedInUserId ? null : model.AssignedTo;
//                if (assignedTo.HasValue)
//                {
//                    var directory = await TaskRecipientDirectory.LoadAsync(_context, loggedInUserId, HttpContext.RequestAborted);
//                    if (!directory.Contacts.Any(c => c.UserId == assignedTo.Value))
//                        return StatusCode(403, new { success = false, message = "Select an active registered contact from your contact list." });
//                }
//                var mentionIds = (model.MentionedUserIds ?? new List<int>()).Distinct().ToList();
//                if (mentionIds.Count > 0)
//                {
//                    if (!model.GroupId.HasValue || mentionIds.Contains(loggedInUserId) || mentionIds.Any(id => id <= 0))
//                        return BadRequest(new { success = false, message = "Mentions must be other registered members of the selected group." });
//                    var validMentionIds = await _context.GroupMembers
//                        .Where(m => m.GroupId == model.GroupId.Value && m.UserId.HasValue &&
//                            mentionIds.Contains(m.UserId.Value) && m.User != null && m.User.IsActive == true)
//                        .Select(m => m.UserId!.Value).Distinct().ToListAsync();
//                    if (validMentionIds.Count != mentionIds.Count)
//                        return BadRequest(new { success = false, message = "One or more mentioned users are not active members of the selected group." });
//                }

//                if (model.GroupId.HasValue)
//                {
//                    bool groupExists = await _context.GroupsUsers
//                        .AnyAsync(g => g.Id == model.GroupId.Value);

//                    if (!groupExists)
//                    {
//                        return BadRequest(new
//                        {
//                            success = false,
//                            message = "Selected group does not exist."
//                        });
//                    }
//                }

//                if (model.GroupId.HasValue && !await _context.GroupsUsers.AnyAsync(g =>
//                    g.Id == model.GroupId.Value && (g.CreatedBy == loggedInUserId ||
//                    g.GroupMembers.Any(m => m.UserId == loggedInUserId))))
//                    return Forbid();

//                await using var transaction = await _context.Database.BeginTransactionAsync();
//                var isTimeBased = model.IsTimeBased.Value;
//                TimeOnly? dueTime = isTimeBased ? model.DueTime : null;

//                var task = new Models.Task
//                {
//                    Title = model.Title.Trim(),
//                    Description = model.Description.Trim(),

//                    IsTimeBased = isTimeBased,

//                    DueDate = model.DueDate,
//                    DueTime = dueTime,

//                    GroupId = model.GroupId,

//                    Latitude = model.Latitude,
//                    Longitude = model.Longitude,
//                    GeofenceRadiusMeters = model.GeofenceRadiusMeters ?? 200,
//                    GeofenceEnabled = model.GeofenceEnabled ?? true,

//                    CreatedBy = loggedInUserId,
//                    AssignedTo = assignedTo,

//                    Status = "Pending",

//                    CreatedAt = AppClock.Now,
//                    UpdatedAt = AppClock.Now
//                };

//                _context.Tasks.Add(task);

//                await _context.SaveChangesAsync();

//                var creator = await _context.Users.AsNoTracking()
//                    .FirstOrDefaultAsync(u => u.Id == loggedInUserId);
//                var creatorName = creator == null ? "A contact" : $"{creator.FirstName} {creator.LastName}".Trim();
//                if (task.GroupId != null)
//                {
//                    var groupName = await _context.GroupsUsers
//                        .Where(g => g.Id == task.GroupId.Value)
//                        .Select(g => g.Name)
//                        .FirstOrDefaultAsync();

//                    var memberIds = await _context.GroupMembers
//                        .Where(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId != null &&
//                            m.UserId != loggedInUserId)
//                        .Select(m => m.UserId!.Value)
//                        .Distinct()
//                        .ToListAsync();

//                    foreach (var receiverId in memberIds)
//                    {
//                        _context.Notifications.Add(new Notification
//                        {
//                            TaskId = task.Id,
//                            UserId = receiverId,
//                            SenderId = loggedInUserId,
//                            Type = "TaskCreated",
//                            Message =
//                                $"{creatorName} created the task \"{task.Title}\"" +
//                                (string.IsNullOrWhiteSpace(groupName)
//                                    ? "."
//                                    : $" in group \"{groupName}\"."),
//                            IsRead = false,
//                            SentAt = AppClock.Now
//                        });
//                    }

//                }
//                else if (assignedTo.HasValue)
//                {
//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = task.Id,
//                        UserId = assignedTo.Value,
//                        SenderId = loggedInUserId,
//                        Type = "TaskAssigned",
//                        Message = $"{creatorName} assigned the task \"{task.Title}\" to you.",
//                        IsRead = false,
//                        SentAt = AppClock.Now
//                    });
//                }
//                else
//                {

//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = task.Id,
//                        UserId = loggedInUserId,
//                        SenderId = loggedInUserId,
//                        Type = "TaskCreated",
//                        Message = $"You created the task \"{task.Title}\" for yourself.",
//                        IsRead = false,
//                        SentAt = AppClock.Now
//                    });
//                }
//                foreach (var mentionedUserId in mentionIds)
//                {
//                    _context.TaskMentions.Add(new TaskMention
//                    {
//                        TaskId = task.Id,
//                        MentionedUserId = mentionedUserId,
//                        MentionedBy = loggedInUserId,
//                        MentionedAt = AppClock.Now
//                    });
//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = task.Id,
//                        UserId = mentionedUserId,
//                        SenderId = loggedInUserId,
//                        Type = "Mention",
//                        IsRead = false,
//                        SentAt = AppClock.Now,
//                        Message = $"{creatorName} mentioned you in task \"{task.Title}\"."
//                    });
//                }
//                await _context.SaveChangesAsync();
//                await transaction.CommitAsync();
//                return Ok(new
//                {
//                    success = true,
//                    message = "Task has been created successfully.",
//                    data = new
//                    {
//                        id = task.Id,
//                        title = task.Title,
//                        description = task.Description,
//                        dueDate = task.DueDate,
//                        dueTime = task.DueTime,
//                        isTimeBased = task.IsTimeBased,
//                        latitude = task.Latitude,
//                        longitude = task.Longitude,
//                        geofenceRadiusMeters = task.GeofenceRadiusMeters,
//                        geofenceEnabled = task.GeofenceEnabled,
//                        groupId = task.GroupId,
//                        status = task.Status,
//                        createdBy = task.CreatedBy,
//                        assignedTo = task.AssignedTo,
//                        createdAt = task.CreatedAt,
//                        updatedAt = task.UpdatedAt
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }
//        [HttpPost("group")]
//        public async Task<IActionResult> CreateGroup([FromBody] CreateGroupRequest request)
//        {
//            if (request == null)
//            {
//                return BadRequest(new
//                {
//                    success = false,
//                    message = "Request body is required."
//                });
//            }

//            if (string.IsNullOrWhiteSpace(request.Name))
//            {
//                return BadRequest(new
//                {
//                    success = false,
//                    message = "Group name is required."
//                });
//            }

//            if (!TryGetCurrentUserId(out int currentUserId))
//            {
//                return Unauthorized(new
//                {
//                    success = false,
//                    message = "Invalid token."
//                });
//            }

//            const int MaxGroupMembers = 10;

//            int requestedMembers = 1
//                + (request.MemberUserIds?.Distinct()
//                    .Count(id => id != currentUserId) ?? 0)
//                + (request.ExternalMembers?
//                    .Count(e => e != null && !string.IsNullOrWhiteSpace(e.Name)) ?? 0);

//            if (requestedMembers > MaxGroupMembers)
//            {
//                return BadRequest(new
//                {
//                    success = false,
//                    code = "GROUP_LIMIT_EXCEEDED",
//                    message = "A group can have a maximum of 10 members, including you."
//                });
//            }

//            using var transaction =
//                await _context.Database.BeginTransactionAsync();

//            try
//            {
//                var group = new GroupsUser
//                {
//                    Name = request.Name.Trim(),
//                    CreatedBy = currentUserId,
//                    CreatedAt = AppClock.Now
//                };

//                _context.GroupsUsers.Add(group);

//                await _context.SaveChangesAsync();

//                var adminMember = new GroupMember
//                {
//                    GroupId = group.Id,
//                    UserId = currentUserId,
//                    Role = "Admin",
//                    AddedAt = AppClock.Now
//                };

//                _context.GroupMembers.Add(adminMember);

//                if (request.MemberUserIds != null &&
//                    request.MemberUserIds.Any())
//                {
//                    foreach (var memberId in request.MemberUserIds.Distinct())
//                    {
//                        if (memberId == currentUserId)
//                            continue;

//                        bool userExists = await _context.Users
//                            .AnyAsync(x => x.Id == memberId);

//                        if (!userExists)
//                            continue;

//                        bool alreadyMember =
//                            await _context.GroupMembers.AnyAsync(x =>
//                                x.GroupId == group.Id &&
//                                x.UserId == memberId);

//                        if (alreadyMember)
//                            continue;

//                        _context.GroupMembers.Add(new GroupMember
//                        {
//                            GroupId = group.Id,
//                            UserId = memberId,
//                            Role = "Member",
//                            AddedAt = AppClock.Now
//                        });
//                    }
//                }

//                if (request.ExternalMembers != null &&
//                    request.ExternalMembers.Any())
//                {
//                    foreach (var member in request.ExternalMembers)
//                    {
//                        if (member == null ||
//                            string.IsNullOrWhiteSpace(member.Name))
//                        {
//                            continue;
//                        }

//                        _context.GroupMembers.Add(new GroupMember
//                        {
//                            GroupId = group.Id,
//                            UserId = null,
//                            Name = member.Name.Trim(),
//                            Phone = string.IsNullOrWhiteSpace(member.Phone)
//                                ? null
//                                : member.Phone.Trim(),
//                            Role = "Member",
//                            AddedAt = AppClock.Now
//                        });
//                    }
//                }

//                await _context.SaveChangesAsync();

//                await transaction.CommitAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Group created successfully.",
//                    data = new
//                    {
//                        groupId = group.Id,
//                        groupName = group.Name,
//                        createdBy = group.CreatedBy,
//                        createdAt = group.CreatedAt
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                await transaction.RollbackAsync();

//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }

//        [HttpPut("{id}")]
//        public async Task<IActionResult> UpdateTask(int id, [FromBody] UpdateTaskRequest request)
//        {
//            try
//            {
//                if (request == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request body is required."
//                    });
//                }

//                if (request.Title?.Trim().Length > 300)
//                    return BadRequest(new { success = false, message = "Title must be 300 characters or fewer." });
//                if (string.IsNullOrWhiteSpace(request.Title))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Title is required."
//                    });
//                }

//                if (string.IsNullOrWhiteSpace(request.Description))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Description is required."
//                    });
//                }

//                if (request.IsTimeBased && !request.DueTime.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "DueTime is required for a time-based task."
//                    });
//                }

//                if (!request.IsTimeBased && request.DueTime.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "DueTime must be empty for a non-time-based task."
//                    });
//                }

//                if (request.Latitude.HasValue != request.Longitude.HasValue)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Latitude and Longitude must be supplied together."
//                    });
//                }

//                if (request.Latitude is < -90 or > 90)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Latitude must be between -90 and 90."
//                    });
//                }

//                if (request.Longitude is < -180 or > 180)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Longitude must be between -180 and 180."
//                    });
//                }

//                if (request.GeofenceRadiusMeters is <= 0 or > 100000)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "GeofenceRadiusMeters must be between 1 and 100000."
//                    });
//                }

//                if (!TryGetCurrentUserId(out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid token."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(x =>
//                        x.Id == id &&
//                        x.CreatedBy == currentUserId);

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found or access denied."
//                    });
//                }

//                task.Title = request.Title.Trim();

//                task.Description = request.Description.Trim();

//                task.DueDate = request.DueDate ?? task.DueDate;

//                task.IsTimeBased = request.IsTimeBased;

//                task.Latitude = request.Latitude;
//                task.Longitude = request.Longitude;
//                if (request.Latitude == null || request.Longitude == null)
//                {
//                    task.GeofenceEnabled = false;
//                }

//                if (request.GeofenceRadiusMeters.HasValue)
//                {
//                    task.GeofenceRadiusMeters = request.GeofenceRadiusMeters.Value;
//                }

//                if (request.GeofenceEnabled.HasValue)
//                {
//                    task.GeofenceEnabled = request.GeofenceEnabled.Value;
//                }

//                if (request.IsTimeBased)
//                {
//                    task.DueTime = request.DueTime;
//                }
//                else
//                {
//                    task.DueTime = null;
//                }

//                task.UpdatedAt = AppClock.Now;

//                var editor = await _context.Users.AsNoTracking()
//                    .FirstOrDefaultAsync(u => u.Id == currentUserId);
//                var editorName = editor == null
//                    ? "A contact"
//                    : $"{editor.FirstName} {editor.LastName}".Trim();

//                var updateReceivers = new List<int>();

//                if (task.GroupId != null)
//                {
//                    updateReceivers = await _context.GroupMembers
//                        .Where(m =>
//                            m.GroupId == task.GroupId.Value &&
//                            m.UserId != null &&
//                            m.UserId != currentUserId)
//                        .Select(m => m.UserId!.Value)
//                        .Distinct()
//                        .ToListAsync();
//                }
//                else if (task.AssignedTo != null &&
//                         task.AssignedTo != currentUserId)
//                {
//                    updateReceivers.Add(task.AssignedTo.Value);
//                }

//                foreach (var receiverId in updateReceivers)
//                {
//                    _context.Notifications.Add(new Notification
//                    {
//                        TaskId = task.Id,
//                        UserId = receiverId,
//                        SenderId = currentUserId,
//                        Type = "TaskUpdated",
//                        Message = $"{editorName} updated the task \"{task.Title}\".",
//                        IsRead = false,
//                        SentAt = AppClock.Now
//                    });
//                }

//                await _context.SaveChangesAsync();

//                return Ok(new
//                {
//                    success = true,
//                    message = "Task updated successfully.",
//                    data = new
//                    {
//                        id = task.Id,
//                        title = task.Title,
//                        description = task.Description,
//                        dueDate = task.DueDate,
//                        dueTime = task.DueTime,
//                        isTimeBased = task.IsTimeBased,
//                        groupId = task.GroupId,
//                        status = task.Status,
//                        createdBy = task.CreatedBy,
//                        assignedTo = task.AssignedTo,
//                        updatedAt = task.UpdatedAt
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }

//        [HttpPost("{taskId}/forward")]
//        public async Task<IActionResult> ForwardTask(int taskId, [FromBody] ForwardTaskRequest request)
//        {
//            try
//            {
//                if (request == null ||
//                    request.ToUserIds == null ||
//                    request.ToUserIds.Count == 0)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Please select at least one user."
//                    });
//                }

//                if (!TryGetCurrentUserId(out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid token."
//                    });
//                }

//                var task = await _context.Tasks
//                    .FirstOrDefaultAsync(x =>
//                        x.Id == taskId &&
//                        (
//                            x.CreatedBy == currentUserId ||
//                            x.AssignedTo == currentUserId ||
//                            (
//                                x.GroupId != null &&
//                                _context.GroupMembers.Any(m =>
//                                    m.GroupId == x.GroupId &&
//                                    m.UserId == currentUserId)
//                            )
//                        ));

//                if (task == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found or access denied."
//                    });
//                }

//                if (string.Equals(task.Status, "Done", StringComparison.OrdinalIgnoreCase) ||
//                    string.Equals(task.Status, "Completed", StringComparison.OrdinalIgnoreCase))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Completed tasks cannot be forwarded."
//                    });
//                }

//                using var transaction =
//                    await _context.Database.BeginTransactionAsync();

//                try
//                {
//                    int forwardedCount = 0;
//                    var forwardedAt = AppClock.Now;

//                    foreach (int userId in request.ToUserIds.Distinct())
//                    {
//                        if (userId == currentUserId)
//                            continue;

//                        bool userExists = await _context.Users
//                            .AnyAsync(x => x.Id == userId && x.IsActive == true);

//                        if (!userExists)
//                            continue;

//                        bool alreadyForwarded =
//                            await _context.ForwardedTasks.AnyAsync(x =>
//                                x.OriginalTaskId == taskId &&
//                                x.ForwardedTo == userId);

//                        if (alreadyForwarded)
//                            continue;

//                        var copy = new Models.Task
//                        {
//                            Title = task.Title,
//                            Description = task.Description,
//                            IsTimeBased = task.IsTimeBased,
//                            DueDate = task.DueDate,
//                            DueTime = task.DueTime,
//                            GroupId = null,
//                            CreatedBy = userId,
//                            AssignedTo = userId,
//                            Status = "Pending",
//                            CreatedAt = forwardedAt,
//                            UpdatedAt = forwardedAt,
//                            Latitude = task.Latitude,
//                            Longitude = task.Longitude,
//                            GeofenceRadiusMeters = task.GeofenceRadiusMeters,
//                            GeofenceEnabled = task.GeofenceEnabled
//                        };

//                        _context.Tasks.Add(copy);
//                        await _context.SaveChangesAsync();

//                        _context.ForwardedTasks.Add(
//                            new ForwardedTask
//                            {
//                                OriginalTaskId = taskId,
//                                ForwardedBy = currentUserId,
//                                ForwardedTo = userId,
//                                ForwardedAt = forwardedAt
//                            });

//                        _context.ForwardedTasks.Add(
//                            new ForwardedTask
//                            {
//                                OriginalTaskId = copy.Id,
//                                ForwardedBy = currentUserId,
//                                ForwardedTo = userId,
//                                ForwardedAt = forwardedAt
//                            });

//                        _context.Notifications.Add(
//                            new Notification
//                            {
//                                TaskId = copy.Id,
//                                UserId = userId,
//                                SenderId = currentUserId,
//                                Type = "TaskForwarded",
//                                Message =
//                                    $"A task \"{task.Title}\" has been forwarded to you.",
//                                IsRead = false,
//                                SentAt = forwardedAt
//                            });

//                        forwardedCount++;
//                    }

//                    await _context.SaveChangesAsync();

//                    await transaction.CommitAsync();

//                    return Ok(new
//                    {
//                        success = true,
//                        message =
//                            $"{forwardedCount} task(s) forwarded successfully."
//                    });
//                }
//                catch (Exception ex)
//                {
//                    HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                    await transaction.RollbackAsync();

//                    return StatusCode(500, new
//                    {
//                        success = false,
//                        message = "The request could not be completed. Please try again."
//                    });
//                }
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }

//        [HttpGet("{taskId}/forward-status")]
//        public async Task<IActionResult> GetForwardStatus(int taskId)
//        {
//            try
//            {
//                if (!TryGetCurrentUserId(out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                bool canAccessTask = await _context.Tasks
//                    .AnyAsync(t =>
//                        t.Id == taskId &&
//                        (
//                            t.CreatedBy == currentUserId ||
//                            t.AssignedTo == currentUserId ||
//                            (
//                                t.GroupId != null &&
//                                _context.GroupMembers.Any(m =>
//                                    m.GroupId == t.GroupId &&
//                                    m.UserId == currentUserId)
//                            )
//                        ));

//                if (!canAccessTask)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Task not found or access denied."
//                    });
//                }

//                var auditRows = await _context.ForwardedTasks
//                    .Where(f =>
//                        f.OriginalTaskId == taskId &&
//                        f.ForwardedBy == currentUserId)
//                    .OrderBy(f => f.Id)
//                    .ToListAsync();

//                var recipients = new List<object>();

//                foreach (var audit in auditRows)
//                {

//                    var delivery = await (
//                        from d in _context.ForwardedTasks
//                        join copyTask in _context.Tasks
//                            on d.OriginalTaskId equals copyTask.Id
//                        where d.ForwardedBy == currentUserId
//                            && d.ForwardedTo == audit.ForwardedTo
//                            && d.Id > audit.Id
//                            && copyTask.CreatedBy == audit.ForwardedTo
//                            && copyTask.AssignedTo == audit.ForwardedTo
//                        orderby d.Id
//                        select d)
//                        .FirstOrDefaultAsync();

//                    Models.Task? copy = null;

//                    if (delivery != null)
//                    {
//                        copy = await _context.Tasks
//                            .FirstOrDefaultAsync(t => t.Id == delivery.OriginalTaskId);
//                    }

//                    var receiver = await _context.Users
//                        .FirstOrDefaultAsync(u => u.Id == audit.ForwardedTo);

//                    var receiverName = receiver != null
//                        ? ($"{receiver.FirstName} {receiver.LastName}").Trim()
//                        : "Unknown";

//                    var status = copy != null
//                        ? (copy.Status ?? "Pending")
//                        : "Pending";

//                    recipients.Add(new
//                    {
//                        userId = audit.ForwardedTo,
//                        name = string.IsNullOrWhiteSpace(receiverName)
//                            ? "User"
//                            : receiverName,
//                        forwardedAt = audit.ForwardedAt,
//                        status,
//                        copyTaskId = copy?.Id,
//                        isIgnored = status == "Ignored",
//                        isDone = status == "Done",
//                        isPending = status != "Ignored" && status != "Done"
//                    });
//                }

//                return Ok(new
//                {
//                    success = true,
//                    message = "Forward status loaded successfully.",
//                    data = recipients
//                });
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }

//        [HttpPut("group/{groupId}/members/{memberId}")]
//        public async Task<IActionResult> UpdateGroupMember(int groupId, int memberId, [FromBody] UpdateGroupMemberDto model)
//        {
//            try
//            {
//                if (!TryGetCurrentUserId(out int currentUserId))
//                {
//                    return Unauthorized(new
//                    {
//                        success = false,
//                        message = "Invalid or expired token."
//                    });
//                }

//                if (model == null)
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Request body is required."
//                    });
//                }

//                var group = await _context.GroupsUsers
//                    .FirstOrDefaultAsync(g => g.Id == groupId);

//                if (group == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Group not found."
//                    });
//                }

//                bool canEdit = group.CreatedBy == currentUserId ||
//                    await _context.GroupMembers.AnyAsync(x =>
//                        x.GroupId == groupId && x.UserId == currentUserId);

//                if (!canEdit)
//                {
//                    return Forbid();
//                }

//                var member = await _context.GroupMembers
//                    .FirstOrDefaultAsync(m => m.Id == memberId && m.GroupId == groupId);

//                if (member == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Group member not found."
//                    });
//                }

//                string name = (model.Name ?? "").Trim();

//                if (string.IsNullOrWhiteSpace(name))
//                {
//                    return BadRequest(new
//                    {
//                        success = false,
//                        message = "Member name is required."
//                    });
//                }

//                if (name.Length > 150)
//                {
//                    name = name[..150];
//                }

//                if (member.UserId != null)
//                {

//                    member.Name = name;
//                }
//                else
//                {
//                    string phone = (model.Phone ?? "").Trim();

//                    if (phone.Length is < 7 or > 20)
//                    {
//                        return BadRequest(new
//                        {
//                            success = false,
//                            message = "Enter a valid phone number (7 to 20 characters)."
//                        });
//                    }

//                    bool phoneExists = await _context.GroupMembers
//                        .AnyAsync(x =>
//                            x.GroupId == groupId &&
//                            x.Id != memberId &&
//                            x.Phone == phone);

//                    if (phoneExists)
//                    {
//                        return BadRequest(new
//                        {
//                            success = false,
//                            message = "This phone number already exists in the selected group."
//                        });
//                    }

//                    member.Name = name;
//                    member.Phone = phone;
//                }

//                await _context.SaveChangesAsync();

//                var user = member.UserId != null
//                    ? await _context.Users
//                        .Where(u => u.Id == member.UserId.Value)
//                        .Select(u => new { u.Email, u.PhoneNumber })
//                        .FirstOrDefaultAsync()
//                    : null;

//                return Ok(new
//                {
//                    success = true,
//                    message = "Member profile updated successfully.",
//                    data = new
//                    {
//                        id = member.Id,
//                        userId = member.UserId,
//                        name = member.Name,
//                        firstName = member.UserId != null ? null : member.Name,
//                        lastName = "",
//                        email = user?.Email,
//                        phone = member.UserId != null
//                            ? user?.PhoneNumber
//                            : member.Phone,
//                        role = member.Role,
//                        isRegistered = member.UserId != null,
//                        addedAt = member.AddedAt
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }

//        [HttpGet("group/{groupId}/members")]
//        public async Task<IActionResult> GetGroupMembers(int groupId)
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

//                var group = await _context.GroupsUsers
//                    .FirstOrDefaultAsync(g =>
//                        g.Id == groupId &&
//                        (
//                            g.CreatedBy == currentUserId ||
//                            g.GroupMembers.Any(m => m.UserId == currentUserId)
//                        ));

//                if (group == null)
//                {
//                    return NotFound(new
//                    {
//                        success = false,
//                        message = "Group not found or you are not a member of this group."
//                    });
//                }

//                var members = await _context.GroupMembers
//                    .Where(m => m.GroupId == groupId)
//                    .Include(m => m.User)
//                    .Select(m => new
//                    {
//                        id = m.Id,
//                        userId = m.UserId,

//                        name = m.UserId != null
//                            ? (!string.IsNullOrWhiteSpace(m.Name)
//                                ? m.Name
//                                : ((m.User!.FirstName ?? "") + " " + (m.User!.LastName ?? "")).Trim())
//                            : (m.Name ?? "External Member"),

//                        firstName = m.UserId != null
//                            ? (!string.IsNullOrWhiteSpace(m.Name)
//                                ? m.Name
//                                : m.User!.FirstName)
//                            : m.Name,

//                        lastName = m.UserId != null
//                            ? m.User!.LastName
//                            : "",

//                        email = m.UserId != null
//                            ? m.User!.Email
//                            : null,

//                        phone = m.UserId != null
//                            ? m.User!.PhoneNumber
//                            : m.Phone,

//                        role = m.Role,

//                        isRegistered = m.UserId != null,

//                        addedAt = m.AddedAt
//                    })
//                    .ToListAsync();

//                return Ok(new
//                {
//                    success = true,

//                    data = new
//                    {
//                        groupId = group.Id,
//                        groupName = group.Name,
//                        totalMembers = members.Count,
//                        members = members
//                    }
//                });
//            }
//            catch (Exception ex)
//            {
//                HttpContext.RequestServices.GetRequiredService<ILogger<ManagmentController>>().LogError(ex, "Request failed");
//                return StatusCode(500, new
//                {
//                    success = false,
//                    message = "The request could not be completed. Please try again."
//                });
//            }
//        }

//    }

//    public class AddGroupMemberDto
//    {
//        public int? UserId { get; set; }

//        [StringLength(150)]
//        public string Name { get; set; } = "";

//        [StringLength(20)]
//        public string Phone { get; set; } = "";
//    }

//    public class CreateTaskDto
//    {
//        [StringLength(300)]
//        public string Title { get; set; } = "";

//        public string Description { get; set; } = "";

//        public DateOnly? DueDate { get; set; }

//        public TimeOnly? DueTime { get; set; }

//        public bool? IsTimeBased { get; set; }

//        public int? GroupId { get; set; }

//        public int? AssignedTo { get; set; }

//        [MaxLength(100)]
//        public List<int>? MentionedUserIds { get; set; } = new();

//        public decimal? Latitude { get; set; }

//        public decimal? Longitude { get; set; }

//        public int? GeofenceRadiusMeters { get; set; }

//        public bool? GeofenceEnabled { get; set; }
//    }

//    public class CreateGroupRequest
//    {
//        [StringLength(150)]
//        public string Name { get; set; } = "";

//        [MaxLength(100)]
//        public List<int> MemberUserIds { get; set; } = new();

//        public List<ExternalMemberDto> ExternalMembers { get; set; } = new();
//    }

//    public class ExternalMemberDto
//    {
//        [StringLength(150)]
//        public string Name { get; set; } = "";

//        [StringLength(20)]
//        public string Phone { get; set; } = "";
//    }

//    public class UpdateGroupMemberDto
//    {
//        [Required, StringLength(150)]
//        public string Name { get; set; } = "";

//        [StringLength(20)]
//        public string? Phone { get; set; }
//    }

//    public class UpdateTaskRequest
//    {
//        [StringLength(300)]
//        public string Title { get; set; } = "";

//        public string Description { get; set; } = "";

//        public DateOnly? DueDate { get; set; }

//        public TimeOnly? DueTime { get; set; }

//        public bool IsTimeBased { get; set; }

//        public decimal? Latitude { get; set; }

//        public decimal? Longitude { get; set; }

//        public int? GeofenceRadiusMeters { get; set; }

//        public bool? GeofenceEnabled { get; set; }
//    }

//    public class ForwardTaskRequest
//    {
//        [MaxLength(100)]
//        public List<int> ToUserIds { get; set; } = new();
//    }
//}
//=======
//>>>>>>> b33a215342458c28bbd01d71ee1413fc82a34541
