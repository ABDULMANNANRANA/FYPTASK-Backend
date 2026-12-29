using System.ComponentModel.DataAnnotations;

namespace TODOLISTAPI.Services;

// ============================================================
// TEMPORARY MEMBER RULES  (single source of truth)
//
// Every place that creates, validates, counts or lists group
// members funnels through here, so the browser/app, the API and
// the background sweeper can never disagree about what "live"
// means.
//
// The fixed window is 24 hours by product decision. It is a
// constant, not client input: the app cannot ask for a longer
// stay, and the server ignores anything the client might send.
// ============================================================

public static class TemporaryMembers
{
    /// <summary>The fixed membership window for a guest member.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>Upper bound for a name, matching GroupMembers.Name (150).</summary>
    public const int NameMaxLength = 150;

    /// <summary>Upper bound for a phone, matching GroupMembers.Phone (20).</summary>
    public const int PhoneMaxLength = 20;

    /// <summary>
    /// The instant a member added right now would expire.
    /// AppClock.Now.Add(Window), truncated to whole seconds so the
    /// value round-trips identically through SQL Server's datetime, JSON
    /// and the phone's clock.
    /// </summary>
    public static DateTime ExpiryForNow()
    {
        var expiry = AppClock.Now.Add(Window);
        return new DateTime(
            expiry.Year, expiry.Month, expiry.Day,
            expiry.Hour, expiry.Minute, expiry.Second,
            DateTimeKind.Unspecified);
    }

    /// <summary>
    /// Is this member still allowed to be counted as a member?
    /// A permanent member (IsTemporary == false) is always live.
    /// A temporary member is live only while ExpiresAtUtc is in the future.
    /// </summary>
    public static bool IsLive(bool isTemporary, DateTime? expiresAtUtc, DateTime nowPkt) =>
        !isTemporary || (expiresAtUtc.HasValue && expiresAtUtc.Value > nowPkt);

    /// <summary>
    /// Same rule, expressed so EF Core can translate it into SQL. Use this
    /// inside an IQueryable so expired guests are filtered in the database
    /// instead of in memory.
    /// </summary>
    public static IQueryable<Models.GroupMember> WhereLive(
        this IQueryable<Models.GroupMember> query, DateTime nowPkt) =>
        query.Where(m => !m.IsTemporary
                         || (m.ExpiresAtUtc != null && m.ExpiresAtUtc > nowPkt));

    /// <summary>
    /// Whole hours left, rounded up — "expires in 24h", "in 1h".
    /// Returns null for a permanent member.
    /// </summary>
    public static int? HoursRemaining(bool isTemporary, DateTime? expiresAtUtc, DateTime nowPkt)
    {
        if (!isTemporary || !expiresAtUtc.HasValue)
        {
            return null;
        }

        var remaining = expiresAtUtc.Value - nowPkt;

        return remaining <= TimeSpan.Zero
            ? 0
            : (int)Math.Ceiling(remaining.TotalHours);
    }
}

/// <summary>
/// Body for POST api/Managment/{groupId}/members/temporary
///
/// Mirrors AddGroupMemberDto (Name + Phone) so the app can reuse the
/// same form and validation feel. UserId is deliberately ABSENT: a
/// temporary member is always an external phone contact. A registered
/// account cannot be given a self-destructing membership, because that
/// would silently revoke access to a real person's account.
/// </summary>
public class AddTemporaryGroupMemberDto
{
    /// <summary>
    /// Optional. Set this to invite a REGISTERED app user for 24 hours.
    ///
    /// When present:
    ///   * UserId is stored on the row, so the feature works for that account
    ///     exactly as it would for a permanent member (assigned tasks, mentions,
    ///     notifications) for the whole 24 hours;
    ///   * Name and Phone are still required so the temporary member has a label
    ///     and a way to be reached, and the phone is checked for duplicates;
    ///   * the account's own stored name is never overwritten.
    ///
    /// When absent, Phone is required and the row is a plain external guest.
    /// </summary>
    public int? UserId { get; set; }

    [Required]
    [StringLength(TemporaryMembers.NameMaxLength, MinimumLength = 1)]
    public string Name { get; set; } = "";

    [StringLength(TemporaryMembers.PhoneMaxLength, MinimumLength = 7)]
    public string Phone { get; set; } = "";
}

/// <summary>
/// Body for POST api/Managment/group/{groupId}/members/{memberId}/extend
/// The extension length is server-side too (a further full window), so
/// this type has no fields and exists only to keep the action explicit
/// and swagger-friendly. Kept for symmetry with the other DTOs.
/// </summary>
public class ExtendTemporaryGroupMemberDto
{
    [StringLength(300)]
    public string? Reason { get; set; }
}
