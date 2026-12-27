using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers;

// ============================================================
// DEVELOPMENT-ONLY GPS SIMULATION (Feature 8 testing aid)
// ------------------------------------------------------------
// Lets the developer (who may only have ONE phone) drive the REAL
// nearest-member assignment workflow with multiple registered test
// accounts and pinned coordinates.
//
// HARD RULES (spec, additional feature):
//   - Disabled in production: appsettings.json ships
//     GpsSimulation:Enabled = false and every endpoint here then
//     refuses with 403, no matter what the client sends.
//   - Restricted to authorized development/testing accounts via
//     GpsSimulation:AllowedUserIds (empty list = any authenticated
//     user while enabled — configure explicitly for shared servers).
//   - Simulated coordinates live in DevLocationOverrides and NEVER
//     overwrite Users.LastLatitude / LastLongitude — real GPS keeps
//     flowing and keeps working (spec: "Do not overwrite actual
//     user GPS coordinates").
//   - The assignment itself is NOT simulated: this controller only
//     plants locations; TaskAssignmentService (the real engine)
//     does everything else, and marks every offer that used a
//     simulated location with IsSimulatedLocation = true.
//   - No hardcoded distances, no predetermined winner: distances are
//     always Haversine-computed by the service from the coordinates
//     supplied here.
// ============================================================
[Authorize]
[Route("api/[controller]")]
[ApiController]
public class GpsSimulationController : ControllerBase
{
    private readonly TodoSmartAlertsContext _context;
    private readonly IConfiguration _configuration;

    public GpsSimulationController(TodoSmartAlertsContext context, IConfiguration configuration)
    {
        _context = context;
        _configuration = configuration;
    }

    private bool SimulationEnabled => _configuration.GetValue<bool>("GpsSimulation:Enabled");

    private bool IsAllowedUser(int userId)
    {
        var allowed = _configuration.GetSection("GpsSimulation:AllowedUserIds").Get<List<int>>()
                      ?? new List<int>();
        return allowed.Count == 0 || allowed.Contains(userId);
    }

    private bool TryGetUserId(out int userId)
    {
        userId = 0;
        var claim = User.FindFirst("UserId")?.Value;
        return int.TryParse(claim, out userId) && userId > 0;
    }

    private IActionResult Gate(int userId)
    {
        if (!SimulationEnabled)
        {
            return StatusCode(403, new
            {
                success = false,
                message = "GPS simulation is disabled. Enable GpsSimulation:Enabled in development configuration only."
            });
        }

        if (!IsAllowedUser(userId))
        {
            return StatusCode(403, new
            {
                success = false,
                message = "This account is not authorized for GPS simulation."
            });
        }

        return null!;
    }

    // --------------------------------------------------------
    // GET api/GpsSimulation/status
    // --------------------------------------------------------
    [HttpGet("status")]
    public IActionResult Status()
    {
        if (!TryGetUserId(out int userId))
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        return Ok(new
        {
            success = true,
            message = SimulationEnabled ? "GPS simulation is enabled." : "GPS simulation is disabled.",
            data = new
            {
                enabled = SimulationEnabled,
                canUse = SimulationEnabled && IsAllowedUser(userId),
                userId,
                maxAgeMinutes = _configuration.GetValue<double?>("TaskAssignment:LocationMaxAgeMinutes") ?? 5d
            }
        });
    }

    // --------------------------------------------------------
    // GET api/GpsSimulation/overrides/{groupId}
    // Members of a group with their real + simulated locations, so
    // the dev panel can show exactly what the assignment engine
    // would use.
    // --------------------------------------------------------
    [HttpGet("overrides/{groupId:int}")]
    public async Task<IActionResult> GetOverrides(int groupId)
    {
        if (!TryGetUserId(out int userId))
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var gate = Gate(userId);
        if (gate != null) return gate;

        var utcNow = TemporaryMembers.NowUtc();

        var members = await _context.GroupMembers.AsNoTracking()
            .Where(m => m.GroupId == groupId &&
                        m.UserId != null &&
                        m.User != null &&
                        m.User.IsActive == true)
            .WhereLive(utcNow)
            .Select(m => new
            {
                userId = m.UserId!.Value,
                name = (m.User!.FirstName + " " + m.User.LastName).Trim(),
                role = m.Role,
                lastLat = m.User!.LastLatitude,
                lastLng = m.User!.LastLongitude,
                lastUpdatedAt = m.User!.LastLocationUpdatedAt
            })
            .ToListAsync();

        var userIds = members.Select(m => m.userId).ToList();
        var overrides = await _context.DevLocationOverrides.AsNoTracking()
            .Where(o => userIds.Contains(o.UserId))
            .ToDictionaryAsync(o => o.UserId);

        var data = members.Select(m =>
        {
            overrides.TryGetValue(m.userId, out var o);
            return new
            {
                m.userId,
                m.name,
                m.role,
                realLocation = m.lastLat == null || m.lastLng == null ? null : new
                {
                    latitude = m.lastLat,
                    longitude = m.lastLng,
                    updatedAt = m.lastUpdatedAt
                },
                simulatedLocation = o == null ? null : new
                {
                    latitude = o.Latitude,
                    longitude = o.Longitude,
                    label = o.Label,
                    updatedAt = o.UpdatedAt
                }
            };
        });

        return Ok(new { success = true, message = "Simulation overrides loaded.", data });
    }

    // --------------------------------------------------------
    // PUT api/GpsSimulation/override
    // { userId?, latitude, longitude, label? }
    // userId omitted = the caller's own account. Setting another
    // member's simulated coordinates requires the caller to pass
    // the authorization gate (same as every endpoint here).
    // --------------------------------------------------------
    [HttpPut("override")]
    public async Task<IActionResult> SetOverride([FromBody] SetOverrideDto dto)
    {
        if (!TryGetUserId(out int userId))
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var gate = Gate(userId);
        if (gate != null) return gate;

        if (dto == null)
        {
            return BadRequest(new { success = false, message = "Request body is required." });
        }

        var target = dto.UserId ?? userId;

        if (!double.IsFinite(dto.Latitude) || dto.Latitude < -90 || dto.Latitude > 90)
        {
            return BadRequest(new { success = false, message = "Latitude must be between -90 and 90." });
        }

        if (!double.IsFinite(dto.Longitude) || dto.Longitude < -180 || dto.Longitude > 180)
        {
            return BadRequest(new { success = false, message = "Longitude must be between -180 and 180." });
        }

        var targetExists = await _context.Users.AsNoTracking().AnyAsync(u => u.Id == target && u.IsActive == true);
        if (!targetExists)
        {
            return NotFound(new { success = false, message = "Target user not found or inactive." });
        }

        var row = await _context.DevLocationOverrides.FirstOrDefaultAsync(o => o.UserId == target);
        if (row == null)
        {
            row = new DevLocationOverride { UserId = target };
            _context.DevLocationOverrides.Add(row);
        }

        // decimal(9,6) — same precision as Users.Last*, so the value the
        // engine reads is exactly the value the developer typed.
        row.Latitude = Math.Round((decimal)dto.Latitude, 6);
        row.Longitude = Math.Round((decimal)dto.Longitude, 6);
        row.Label = string.IsNullOrWhiteSpace(dto.Label) ? null : dto.Label.Trim();
        row.UpdatedAt = DateTime.Now;

        await _context.SaveChangesAsync();

        return Ok(new
        {
            success = true,
            message = $"Simulated location saved for user {target}. This is test data only.",
            data = new
            {
                userId = target,
                latitude = row.Latitude,
                longitude = row.Longitude,
                label = row.Label,
                isSimulated = true,
                updatedAt = row.UpdatedAt
            }
        });
    }

    // --------------------------------------------------------
    // DELETE api/GpsSimulation/override/{userId}
    // Clears a simulated location — the account falls back to its
    // real GPS immediately.
    // --------------------------------------------------------
    [HttpDelete("override/{userId:int}")]
    public async Task<IActionResult> ClearOverride(int userId)
    {
        if (!TryGetUserId(out int callerId))
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var gate = Gate(callerId);
        if (gate != null) return gate;

        var row = await _context.DevLocationOverrides.FirstOrDefaultAsync(o => o.UserId == userId);
        if (row == null)
        {
            return NotFound(new { success = false, message = "No simulated location exists for this user." });
        }

        _context.DevLocationOverrides.Remove(row);
        await _context.SaveChangesAsync();

        return Ok(new
        {
            success = true,
            message = $"Simulated location cleared for user {userId}; real GPS applies again.",
            data = new { userId, cleared = true }
        });
    }

    // --------------------------------------------------------
    // POST api/GpsSimulation/auto-fill
    // ONE-TAP TEST SETUP for the single-phone developer (spec:
    // multi-user simulation without multiple devices).
    //
    //   - A member whose REAL GPS is fresh (within
    //     TaskAssignment:LocationMaxAgeMinutes) and who has no
    //     override KEEPS their real location — nothing is written.
    //   - A member that already has an override keeps it, unless
    //     OverwriteExisting = true.
    //   - Every remaining live member is automatically given a
    //     simulated position on a ring around the center (usually
    //     the task destination): distance = StartMeters +
    //     ringIndex * StepMeters, bearing spread with the golden
    //     angle so the points do not sit on one line.
    //
    // Test data only — DevLocationOverrides rows; Users.Last* is
    // never touched. The engine still computes real Haversine
    // distances and the real offer order from these coordinates.
    // --------------------------------------------------------
    [HttpPost("auto-fill")]
    public async Task<IActionResult> AutoFill([FromBody] AutoFillDto dto)
    {
        if (!TryGetUserId(out int userId))
        {
            return Unauthorized(new { success = false, message = "Invalid or expired token." });
        }

        var gate = Gate(userId);
        if (gate != null) return gate;

        if (dto == null)
        {
            return BadRequest(new { success = false, message = "Request body is required." });
        }

        if (dto.GroupId <= 0)
        {
            return BadRequest(new { success = false, message = "GroupId is required." });
        }

        if (!double.IsFinite(dto.CenterLatitude) || dto.CenterLatitude < -90 || dto.CenterLatitude > 90 ||
            !double.IsFinite(dto.CenterLongitude) || dto.CenterLongitude < -180 || dto.CenterLongitude > 180)
        {
            return BadRequest(new { success = false, message = "Center coordinates are invalid." });
        }

        var start = double.IsFinite(dto.StartMeters) && dto.StartMeters > 0 ? Math.Min(dto.StartMeters, 50000) : 500d;
        var step = double.IsFinite(dto.StepMeters) && dto.StepMeters > 0 ? Math.Min(dto.StepMeters, 50000) : 1000d;

        var maxAgeMinutes = _configuration.GetValue<double?>("TaskAssignment:LocationMaxAgeMinutes") ?? 5d;
        var utcNow = TemporaryMembers.NowUtc();
        var localNow = DateTime.Now;

        var members = await _context.GroupMembers.AsNoTracking()
            .Where(m => m.GroupId == dto.GroupId &&
                        m.UserId != null &&
                        m.User != null &&
                        m.User.IsActive == true)
            .WhereLive(utcNow)
            .Select(m => new
            {
                userId = m.UserId!.Value,
                name = (m.User!.FirstName + " " + m.User.LastName).Trim(),
                lastLat = m.User!.LastLatitude,
                lastLng = m.User!.LastLongitude,
                lastUpdatedAt = m.User!.LastLocationUpdatedAt
            })
            .OrderBy(m => m.userId)
            .ToListAsync();

        if (members.Count == 0)
        {
            return NotFound(new { success = false, message = "No live members found in this group." });
        }

        var memberIds = members.Select(m => m.userId).ToList();
        var existingOverrides = await _context.DevLocationOverrides
            .Where(o => memberIds.Contains(o.UserId))
            .ToDictionaryAsync(o => o.UserId);

        const double MetersPerDegreeLat = 111320d;
        var metersPerDegreeLng = MetersPerDegreeLat * Math.Cos(Math.PI / 180.0 * dto.CenterLatitude);
        if (Math.Abs(metersPerDegreeLng) < 1d) metersPerDegreeLng = 1d; // polar-guard, never hit in practice

        var results = new List<object>();
        var autoFilled = 0;
        var keptReal = 0;
        var keptSim = 0;
        var ringIndex = 0;

        foreach (var member in members)
        {
            var freshReal = member.lastLat != null &&
                            member.lastLng != null &&
                            member.lastUpdatedAt != null &&
                            (localNow - member.lastUpdatedAt.Value).TotalMinutes <= maxAgeMinutes;

            var hasOverride = existingOverrides.TryGetValue(member.userId, out var overrideRow);

            if (freshReal && !hasOverride)
            {
                // The "one member with a live phone" case — their real
                // GPS is what the engine would use, so leave it alone.
                keptReal++;
                results.Add(new
                {
                    member.userId,
                    member.name,
                    action = "kept-real-fresh",
                    latitude = member.lastLat,
                    longitude = member.lastLng,
                    isSimulated = false
                });
                continue;
            }

            if (hasOverride && !dto.OverwriteExisting)
            {
                keptSim++;
                results.Add(new
                {
                    member.userId,
                    member.name,
                    action = "kept-existing-sim",
                    latitude = overrideRow!.Latitude,
                    longitude = overrideRow.Longitude,
                    isSimulated = true
                });
                continue;
            }

            // Golden-angle bearing spread: even ring counts look natural.
            var bearingDeg = (ringIndex * 137.508) % 360d;
            var bearingRad = bearingDeg * Math.PI / 180.0;
            var distanceMeters = start + ringIndex * step;

            var lat = dto.CenterLatitude +
                      distanceMeters * Math.Cos(bearingRad) / MetersPerDegreeLat;
            var lng = dto.CenterLongitude +
                      distanceMeters * Math.Sin(bearingRad) / metersPerDegreeLng;

            lat = Math.Clamp(lat, -85d, 85d);
            lng = Math.Clamp(lng, -180d, 180d);

            if (hasOverride)
            {
                overrideRow!.Latitude = Math.Round((decimal)lat, 6);
                overrideRow.Longitude = Math.Round((decimal)lng, 6);
                overrideRow.Label = "auto-fill";
                overrideRow.UpdatedAt = localNow;
            }
            else
            {
                _context.DevLocationOverrides.Add(new DevLocationOverride
                {
                    UserId = member.userId,
                    Latitude = Math.Round((decimal)lat, 6),
                    Longitude = Math.Round((decimal)lng, 6),
                    Label = "auto-fill",
                    UpdatedAt = localNow
                });
            }

            ringIndex++;
            autoFilled++;
            results.Add(new
            {
                member.userId,
                member.name,
                action = hasOverride ? "replaced" : "auto-set",
                latitude = Math.Round((decimal)lat, 6),
                longitude = Math.Round((decimal)lng, 6),
                approxDistanceMeters = distanceMeters,
                isSimulated = true
            });
        }

        await _context.SaveChangesAsync();

        return Ok(new
        {
            success = true,
            message = $"Auto-filled {autoFilled} member(s) around the destination; " +
                      $"{keptReal} kept fresh real GPS, {keptSim} kept existing simulated positions. Test data only.",
            data = new
            {
                groupId = dto.GroupId,
                autoFilled,
                keptRealFresh = keptReal,
                keptExistingSim = keptSim,
                members = results
            }
        });
    }
}

public class AutoFillDto
{
    /// <summary>Group whose live members should receive test positions.</summary>
    public int GroupId { get; set; }

    /// <summary>Ring center — normally the task destination.</summary>
    public double CenterLatitude { get; set; }

    public double CenterLongitude { get; set; }

    /// <summary>Distance of the first ring from the center (default 500 m).</summary>
    public double StartMeters { get; set; } = 500;

    /// <summary>Distance added per additional member (default 1000 m).</summary>
    public double StepMeters { get; set; } = 1000;

    /// <summary>When true, existing overrides are re-placed on the ring too.</summary>
    public bool OverwriteExisting { get; set; }
}

public class SetOverrideDto
{
    /// <summary>Target test account; null = the caller's own account.</summary>
    public int? UserId { get; set; }

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    public string? Label { get; set; }
}
