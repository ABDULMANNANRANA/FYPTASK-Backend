using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers;

/// <summary>
/// ============================================================
/// PUSH DEVICE REGISTRATION
/// ============================================================
///
/// New endpoints only — no existing route, request or response was
/// changed, so the current app keeps working untouched while it is
/// upgraded to FCM.
///
///   POST   /api/Push/devices   register/refresh this device's FCM token
///   DELETE /api/Push/devices   deactivate it (sign-out / token rotation)
///   GET    /api/Push/devices   list my devices (diagnostics)
///   GET    /api/Push/status    is push configured on the server?
///
/// The token always comes from the request body and the OWNER always
/// comes from the JWT, so a client can never register a token against
/// somebody else's account.
/// ============================================================
[Route("api/[controller]")]
[ApiController]
[Authorize]
public class PushController(PushNotificationService push) : ControllerBase
{
    private int? CurrentUserId
    {
        get
        {
            var claim = User.FindFirstValue(ClaimTypes.NameIdentifier)
                        ?? User.FindFirstValue("UserId");

            return int.TryParse(claim, out var id) ? id : null;
        }
    }

    [HttpPost("devices")]
    public async Task<IActionResult> RegisterDevice([FromBody] RegisterDeviceRequest request)
    {
        if (CurrentUserId is not int userId) return Unauthorized();

        if (request == null || string.IsNullOrWhiteSpace(request.Token))
        {
            return BadRequest(new { success = false, message = "A device token is required." });
        }

        var result = await push.RegisterDeviceAsync(
            userId,
            request.Token,
            request.Platform,
            request.DeviceId,
            request.AppVersion);

        return Ok(new
        {
            success = true,
            message = "Device registered for push notifications.",
            data = new
            {
                id = result.Id,
                platform = result.Platform,
                isActive = result.IsActive,
                pushConfigured = push.IsConfigured
            }
        });
    }

    [HttpDelete("devices")]
    public async Task<IActionResult> UnregisterDevice([FromBody] RegisterDeviceRequest request)
    {
        if (CurrentUserId is not int userId) return Unauthorized();

        if (request == null || string.IsNullOrWhiteSpace(request.Token))
        {
            return BadRequest(new { success = false, message = "A device token is required." });
        }

        var removed = await push.UnregisterDeviceAsync(userId, request.Token);

        return Ok(new
        {
            success = true,
            message = removed
                ? "Device unregistered. It will no longer receive push notifications."
                : "No active registration was found for this device.",
            data = new { removed }
        });
    }

    [HttpGet("devices")]
    public async Task<IActionResult> ListDevices()
    {
        if (CurrentUserId is not int userId) return Unauthorized();

        var devices = await push.ListDevicesAsync(userId);

        return Ok(new { success = true, data = devices });
    }

    /// <summary>
    /// Lets the app tell the user the truth: if the server has no Firebase
    /// credentials, the client shows "in-app notifications only" instead of
    /// pretending push is working.
    /// </summary>
    [HttpGet("status")]
    [AllowAnonymous]
    public IActionResult Status() => Ok(new
    {
        success = true,
        data = new
        {
            configured = push.IsConfigured,
            provider = push.ProviderName
        }
    });
}

public class RegisterDeviceRequest
{
    [Required]
    [StringLength(255, MinimumLength = 8)]
    public string Token { get; set; } = "";

    [StringLength(20)]
    public string? Platform { get; set; }

    [StringLength(128)]
    public string? DeviceId { get; set; }

    [StringLength(64)]
    public string? AppVersion { get; set; }
}