using System;

namespace TODOLISTAPI.Models;

// ============================================================
// VIP PERSONS MANAGEMENT
// ------------------------------------------------------------
// A user's own private "important people" list — personal notes
// about people who matter to them (Mother, Father, Best Friend...).
// Deliberately NOT wired into PersonalContacts/ContactRequests (the
// task-assignment directory) or GroupMembers: a VIP person is never
// a registered app account, never selectable as a task recipient,
// and never a group member. Adding/removing one never touches any
// other table — see Controllers/VipPersonController.cs.
// ============================================================
public partial class VipPerson
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public string PersonName { get; set; } = null!;

    /// <summary>One of the fixed relationship options, or "Other".</summary>
    public string Relationship { get; set; } = null!;

    /// <summary>Only set when Relationship == "Other".</summary>
    public string? CustomRelationship { get; set; }

    public string? PhoneNumber { get; set; }

    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public virtual User User { get; set; } = null!;
}
