using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TODOLISTAPI.Services;

/// <summary>
/// A push message ready for delivery. Data-only by design (see
/// PushNotificationService for why the client, not Google, displays it).
/// </summary>
public sealed record PushMessage(
    IReadOnlyDictionary<string, string> Data,
    string CollapseKey,
    TimeSpan TimeToLive);

/// <summary>Per-token outcome, so the caller can prune dead tokens itself.</summary>
public sealed record PushSendResult(
    string Token,
    bool Success,
    bool IsPermanentFailure,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// The one seam between this application and a push provider. Chosen so the
/// backend still starts, builds and serves every existing feature when no
/// Firebase credentials are present (PushSenderFactory then supplies
/// <see cref="DisabledPushSender"/>, and the app keeps working exactly as it
/// did before FCM existed — the 15 s polling watcher is untouched).
/// </summary>
public interface IPushSender
{
    /// <summary>True when a real provider is configured and can attempt delivery.</summary>
    bool IsConfigured { get; }

    /// <summary>Human label used by GET /api/Push/status.</summary>
    string ProviderName { get; }

    /// <summary>Sends one logical message to many device tokens.</summary>
    Task<IReadOnlyList<PushSendResult>> SendAsync(
        IReadOnlyCollection<string> tokens,
        PushMessage message,
        CancellationToken cancellationToken = default);
}