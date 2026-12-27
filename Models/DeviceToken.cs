using System;

namespace TODOLISTAPI.Models;

/// <summary>
/// ============================================================
/// DEVICE PUSH TOKEN (Firebase Cloud Messaging)
/// ============================================================
///
/// One row per (user, device) pair. A user may legitimately have
/// several: phone + tablet, or an old phone they have not wiped.
/// A single device may also change hands, in which case the SAME
/// FCM token is reassigned to the new user rather than duplicated —
/// FCM tokens are unique per app-install, not per user, so the token
/// column is UNIQUE and owned by whoever signed in last.
///
/// Nothing here reads or stores credentials. Only the opaque FCM
/// registration token the client received from Google is stored,
/// and it is worthless without the server's private service-account
/// key (see Services/Push/PushSenderFactory).
///
/// Lifecycle:
///   * client registers on launch / sign-in  -> up to date, IsActive = 1
///   * client signs out                     -> IsActive = 0
///   * FCM says UNREGISTERED / INVALID_ARGUMENT -> IsActive = 0
///     (app uninstalled, data cleared, token rotated)
///   * reinstall produces a new token, so the old row simply goes stale
///
/// Deleting a row is never necessary for correctness — deactivating
/// keeps a small audit trail of how many devices a user had — but the
/// FK cascades on user deletion so no orphan rows survive.
/// ============================================================
public partial class DeviceToken
{
    public int Id { get; set; }

    /// <summary>Owner. FK -> Users, cascade delete.</summary>
    public int UserId { get; set; }

    /// <summary>
    /// The FCM registration token. Globally unique: a token identifies an
    /// app install, so it can only belong to one account at a time.
    /// </summary>
    public string Token { get; set; } = null!;

    /// <summary>"android" / "ios" — for diagnostics and per-platform payload limits.</summary>
    public string Platform { get; set; } = "android";

    /// <summary>Optional stable device identifier supplied by the client.</summary>
    public string? DeviceId { get; set; }

    /// <summary>Optional client build label, e.g. "1.0.0 (12)".</summary>
    public string? AppVersion { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Consecutive transient delivery failures. Reset on any successful send.</summary>
    public int FailureCount { get; set; }

    /// <summary>Last error reported by FCM, truncated for diagnostics.</summary>
    public string? LastError { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>Refreshed every time the app registers/heartbeats this token.</summary>
    public DateTime LastSeenAtUtc { get; set; }

    public virtual User User { get; set; } = null!;
}