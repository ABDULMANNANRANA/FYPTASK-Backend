using System.ComponentModel.DataAnnotations;



using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AccountController(TodoSmartAlertsContext context) : ControllerBase
{
    private int? CurrentUserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? User.FindFirstValue("UserId"), out var id) ? id : null;

    [HttpGet("profile")]
    public async Task<IActionResult> Profile()
    {
        var user = await context.Users.AsNoTracking()
            .Where(u => u.Id == CurrentUserId && u.IsActive == true)
            .Select(u => new {
                userId = u.Id,
                fullName = (u.FirstName + " " + u.LastName).Trim(),
                email = u.Email,
                phoneNumber = u.PhoneNumber
            }).SingleOrDefaultAsync();
        return user == null ? Unauthorized(new { success = false, message = "Account unavailable. Please sign in again." })
            : Ok(new { success = true, data = user });
    }

    [HttpPost("change-password")]
    [EnableRateLimiting("authentication")]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request)
    {
        var user = await context.Users.AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == CurrentUserId && u.IsActive == true);
        if (user == null) return Unauthorized(new { success = false, message = "Account unavailable. Please sign in again." });
        // Passwords are stored in plaintext by Register/Login (see AuthController.cs:
        // "Password = request.Password" and "x.Password == request.Password"), so Change Password must
        // verify and store plaintext too. Previously this used PasswordHasher: verification always failed
        // for plaintext users, and any hashed value saved here could never match Login afterwards.
        // NOTE: plaintext storage is insecure and is kept only for consistency with the existing
        // Register/Login flow (FYP scope). The proper fix is to hash in all three places together.
        if (!string.Equals(user.Password, request.CurrentPassword, StringComparison.Ordinal))
            return BadRequest(new { success = false, message = "Current password is incorrect." });
        if (request.NewPassword == request.CurrentPassword)
            return BadRequest(new { success = false, message = "Choose a different new password." });
        var oldPassword = user.Password;
        // Only the authenticated user's password changes. A concurrent change must not be overwritten.
        var changed = await context.Users.Where(u => u.Id == user.Id && u.Password == oldPassword && u.IsActive == true)
            .ExecuteUpdateAsync(update => update.SetProperty(u => u.Password, request.NewPassword));
        return changed == 1 ? Ok(new { success = true, message = "Password changed successfully." })
            : Conflict(new { success = false, message = "Account changed. Please sign in again before retrying." });
    }
}

public class ChangePasswordRequest
{
    [Required, StringLength(128)] public string CurrentPassword { get; set; } = "";
    [Required, StringLength(128, MinimumLength = 8)] public string NewPassword { get; set; } = "";
    [Required, Compare(nameof(NewPassword))] public string ConfirmPassword { get; set; } = "";
}
