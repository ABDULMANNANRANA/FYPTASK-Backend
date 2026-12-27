using System;

namespace TODOLISTAPI.Models;

// ============================================================
// DEVELOPMENT-ONLY GPS SIMULATION OVERRIDE (Feature 8 testing aid)
// ------------------------------------------------------------
// One row per test account whose coordinates are supplied by the
// developer instead of real GPS. NOTHING here ever writes to
// Users.LastLatitude / LastLongitude — real GPS data is never
// overwritten. Services/TaskAssignmentService prefers an override
// ONLY while GpsSimulation:Enabled is true in configuration
// (appsettings.json ships false; appsettings.Development.json turns
// it on for local dev/FYP demos), and every response carries
// IsSimulatedLocation = true so simulated data is clearly
// identified as test data.
//
// Controlled by Controllers/GpsSimulationController, which refuses
// every endpoint unless simulation is enabled AND the caller is an
// authorized development/testing account.
// ============================================================
public partial class DevLocationOverride
{
    /// <summary>PK = the test account this simulated coordinate belongs to.</summary>
    public int UserId { get; set; }

    public decimal Latitude { get; set; }

    public decimal Longitude { get; set; }

    /// <summary>Optional human label, e.g. "Member A - 500m from shop".</summary>
    public string? Label { get; set; }

    public DateTime UpdatedAt { get; set; }

    public virtual User User { get; set; } = null!;
}