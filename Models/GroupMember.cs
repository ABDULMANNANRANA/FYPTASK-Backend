using System;
using System.Collections.Generic;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Models;

public partial class GroupMember
{
    public int Id { get; set; }

    public int GroupId { get; set; }

    public int? UserId { get; set; }

    public string? Name { get; set; }

    public string? Phone { get; set; }

    public string Role { get; set; } = null!;

    public DateTime AddedAt { get; set; }

    // ============================================================
    // TEMPORARY MEMBERSHIP  (auto-expiring group members)
    //
    // A temporary member is an ordinary GroupMembers row that also
    // carries an expiry instant. Nothing else in the system changes:
    // task assignment, mentions, forwarding and the group dashboard
    // all keep working exactly as they do today. The row simply
    // stops being served once the instant passes, and is then
    // physically deleted by Services/TemporaryMemberSweeper.
    //
    // All three columns are nullable / defaulted, so EVERY existing
    // row keeps behaving as a permanent member. There is no data
    // migration to perform, only a schema change.
    //
    // ExpiresAtUtc is ALWAYS written and compared in UTC. The rest of
    // this schema uses AppClock.Now (server local time); mixing the
    // two would shift every countdown by the server's UTC offset, so
    // these two columns are strictly UTC-only. See the comment on
    // TemporaryMemberSweeper for the reasoning.
    // ============================================================
    public bool IsTemporary { get; set; }

    public DateTime? ExpiresAtUtc { get; set; }

    // Who invited this temporary member (audit trail). Plain scalar,
    // intentionally NOT a navigation property, so EF does not create
    // a second relationship to Users on a table that already has one
    // — that would change delete behaviour across the whole schema.
    public int? AddedBy { get; set; }

    public virtual GroupsUser Group { get; set; } = null!;

    public virtual User? User { get; set; }
}
