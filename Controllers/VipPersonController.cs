using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers;

// ============================================================
// VIP PERSONS MANAGEMENT
// ------------------------------------------------------------
// A user's own private "important people" list — personal, never a
// registered account, never a group member, never a task-assignment
// recipient. Every action here is scoped to the caller's own
// VipPersons rows only (UserId taken from the JWT claim, never from
// the request body/route — matching the house rule used throughout
// this API). Nothing here reads or writes Users, GroupMembers,
// GroupsUser, Tasks, Notifications, or any other existing table.
// ============================================================
[Authorize]
[Route("api/[controller]")]
[ApiController]
public class VipPersonController : ControllerBase
{
    private readonly TodoSmartAlertsContext _context;

    public VipPersonController(TodoSmartAlertsContext context)
    {
        _context = context;
    }

    /// <summary>Fixed relationship options the frontend dropdown offers; "Other" always allowed too.</summary>
    private static readonly string[] RelationshipOptions =
    {
        "Mother", "Father", "Brother", "Sister", "Wife", "Husband",
        "Son", "Daughter", "Friend", "Relative", "Other"
    };

    private int? GetCurrentUserId()
    {
        var claim = User.FindFirst("UserId")?.Value
                    ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return int.TryParse(claim, out var id) && id > 0 ? id : (int?)null;
    }

    private static object ToDto(VipPerson v) => new
    {
        id = v.Id,
        personName = v.PersonName,
        relationship = v.Relationship,
        customRelationship = v.CustomRelationship,
        phoneNumber = v.PhoneNumber,
        notes = v.Notes,
        createdAt = v.CreatedAt,
        updatedAt = v.UpdatedAt
    };

    /// <summary>
    /// Validates the shared fields of a create/update request. Returns an
    /// error message, or null when everything is valid.
    /// </summary>
    private static string? ValidatePersonFields(
        string? personName, string? relationship, string? customRelationship, string? phoneNumber, string? notes,
        out string cleanName, out string cleanRelationship, out string? cleanCustomRelationship,
        out string? cleanPhone, out string? cleanNotes)
    {
        cleanName = (personName ?? "").Trim();
        cleanRelationship = (relationship ?? "").Trim();
        cleanCustomRelationship = string.IsNullOrWhiteSpace(customRelationship) ? null : customRelationship.Trim();
        cleanPhone = string.IsNullOrWhiteSpace(phoneNumber) ? null : phoneNumber.Trim();
        cleanNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();

        if (cleanName.Length == 0)
        {
            return "Person name is required.";
        }

        if (cleanName.Length > 150)
        {
            return "Person name must be 150 characters or fewer.";
        }

        if (cleanRelationship.Length == 0 || !RelationshipOptions.Contains(cleanRelationship, StringComparer.OrdinalIgnoreCase))
        {
            return "Please select a valid relationship.";
        }

        if (string.Equals(cleanRelationship, "Other", StringComparison.OrdinalIgnoreCase) && cleanCustomRelationship == null)
        {
            return "Please enter a custom relationship.";
        }

        if (!string.Equals(cleanRelationship, "Other", StringComparison.OrdinalIgnoreCase))
        {
            // A custom relationship is meaningless unless "Other" was chosen.
            cleanCustomRelationship = null;
        }
        else if (cleanCustomRelationship!.Length > 150)
        {
            return "Custom relationship must be 150 characters or fewer.";
        }

        if (cleanPhone != null)
        {
            var digits = new string(cleanPhone.Where(char.IsDigit).ToArray());
            if (digits.Length < 7 || digits.Length > 17)
            {
                return "Enter a valid phone number.";
            }
        }

        if (cleanNotes != null && cleanNotes.Length > 1000)
        {
            return "Notes must be 1000 characters or fewer.";
        }

        return null;
    }

    // --------------------------------------------------------
    // GET api/VipPerson
    // --------------------------------------------------------
    [HttpGet]
    public async Task<IActionResult> GetVipPersons()
    {
        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var people = await _context.VipPersons.AsNoTracking()
            .Where(v => v.UserId == userId.Value)
            .OrderBy(v => v.PersonName)
            .ToListAsync();

        return Ok(new
        {
            success = true,
            message = "VIP persons loaded successfully.",
            totalCount = people.Count,
            data = people.Select(ToDto)
        });
    }

    // --------------------------------------------------------
    // GET api/VipPerson/vip-user-ids
    // ------------------------------------------------------------
    // Every registered user id that matches one of the caller's own
    // VIP persons by phone number (see Services/VipPersonMatcher.cs).
    // Used by the frontend to show a VIP badge wherever a person's
    // numeric id is already displayed (contact profile, group member
    // list, task "assigned to"/"created by"), without exposing any
    // VIP person's name/notes to those other screens.
    // --------------------------------------------------------
    [HttpGet("vip-user-ids")]
    public async Task<IActionResult> GetVipUserIds()
    {
        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var vipUserIds = await VipPersonMatcher.GetVipUserIdsAsync(_context, userId.Value);

        return Ok(new { success = true, message = "VIP user ids loaded successfully.", data = vipUserIds });
    }

    // --------------------------------------------------------
    // GET api/VipPerson/{id}
    // --------------------------------------------------------
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetVipPerson(int id)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var person = await _context.VipPersons.AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == id && v.UserId == userId.Value);

        if (person == null)
        {
            return NotFound(new { success = false, message = "VIP person not found." });
        }

        return Ok(new { success = true, message = "VIP person loaded successfully.", data = ToDto(person) });
    }

    // --------------------------------------------------------
    // POST api/VipPerson
    // --------------------------------------------------------
    [HttpPost]
    public async Task<IActionResult> CreateVipPerson([FromBody] VipPersonRequest request)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        if (request == null)
        {
            return BadRequest(new { success = false, message = "Request body is required." });
        }

        var error = ValidatePersonFields(
            request.PersonName, request.Relationship, request.CustomRelationship, request.PhoneNumber, request.Notes,
            out var name, out var relationship, out var customRelationship, out var phone, out var notes);

        if (error != null)
        {
            return BadRequest(new { success = false, message = error });
        }

        var duplicate = await _context.VipPersons.AsNoTracking()
            .AnyAsync(v => v.UserId == userId.Value && v.PersonName.ToLower() == name.ToLower());

        if (duplicate)
        {
            return Conflict(new { success = false, message = $"\"{name}\" is already in your VIP persons list." });
        }

        var now = AppClock.Now;
        var person = new VipPerson
        {
            UserId = userId.Value,
            PersonName = name,
            Relationship = relationship,
            CustomRelationship = customRelationship,
            PhoneNumber = phone,
            Notes = notes,
            CreatedAt = now
        };

        _context.VipPersons.Add(person);
        await _context.SaveChangesAsync();

        return Ok(new { success = true, message = "VIP person saved successfully.", data = ToDto(person) });
    }

    // --------------------------------------------------------
    // PUT api/VipPerson/{id}
    // --------------------------------------------------------
    [HttpPut("{id:int}")]
    public async Task<IActionResult> UpdateVipPerson(int id, [FromBody] VipPersonRequest request)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        if (request == null)
        {
            return BadRequest(new { success = false, message = "Request body is required." });
        }

        var person = await _context.VipPersons
            .FirstOrDefaultAsync(v => v.Id == id && v.UserId == userId.Value);

        if (person == null)
        {
            return NotFound(new { success = false, message = "VIP person not found." });
        }

        var error = ValidatePersonFields(
            request.PersonName, request.Relationship, request.CustomRelationship, request.PhoneNumber, request.Notes,
            out var name, out var relationship, out var customRelationship, out var phone, out var notes);

        if (error != null)
        {
            return BadRequest(new { success = false, message = error });
        }

        var duplicate = await _context.VipPersons.AsNoTracking()
            .AnyAsync(v => v.UserId == userId.Value && v.Id != id && v.PersonName.ToLower() == name.ToLower());

        if (duplicate)
        {
            return Conflict(new { success = false, message = $"\"{name}\" is already in your VIP persons list." });
        }

        person.PersonName = name;
        person.Relationship = relationship;
        person.CustomRelationship = customRelationship;
        person.PhoneNumber = phone;
        person.Notes = notes;
        person.UpdatedAt = AppClock.Now;

        await _context.SaveChangesAsync();

        return Ok(new { success = true, message = "VIP person updated successfully.", data = ToDto(person) });
    }

    // --------------------------------------------------------
    // DELETE api/VipPerson/{id}
    // --------------------------------------------------------
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> DeleteVipPerson(int id)
    {
        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var person = await _context.VipPersons
            .FirstOrDefaultAsync(v => v.Id == id && v.UserId == userId.Value);

        if (person == null)
        {
            return NotFound(new { success = false, message = "VIP person not found." });
        }

        _context.VipPersons.Remove(person);
        await _context.SaveChangesAsync();

        return Ok(new { success = true, message = "VIP person removed successfully.", data = new { id } });
    }
}

public class VipPersonRequest
{
    public string? PersonName { get; set; }
    public string? Relationship { get; set; }
    public string? CustomRelationship { get; set; }
    public string? PhoneNumber { get; set; }
    public string? Notes { get; set; }
}
