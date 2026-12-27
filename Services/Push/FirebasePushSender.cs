using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Logging;

namespace TODOLISTAPI.Services;

/// <summary>
/// Firebase Cloud Messaging implementation of <see cref="IPushSender"/>.
///
/// MESSAGES ARE DATA-ONLY, ON PURPOSE.
///   A "notification" payload is displayed by the OS and never reaches the
///   React Native layer while the app is backgrounded, so the client could
///   not deduplicate it against the 15 s polling watcher or route it to the
///   right screen. A data payload is delivered to onMessage /
///   onBackgroundMessage, and the app builds the local notification itself
///   through the notification path it already had. Result: one notifier,
///   one channel, one navigation handler, no duplicates.
///
/// ERRORS
///   FCM distinguishes permanent (token is dead) from transient failures.
///   Only permanent ones deactivate a token: marking a token dead because
///   Google was briefly unavailable would silently stop that user's alerts.
/// </summary>
public sealed class FirebasePushSender : IPushSender
{
    private readonly FirebaseMessaging _messaging;
    private readonly ILogger<FirebasePushSender> _logger;

    /// <summary>FCM's hard limit for a multicast send.</summary>
    private const int MaxTokensPerRequest = 500;

    public FirebasePushSender(FirebaseApp app, ILogger<FirebasePushSender> logger)
    {
        _messaging = FirebaseMessaging.GetMessaging(app);
        _logger = logger;
    }

    public bool IsConfigured => true;

    public string ProviderName => "firebase";

    public async Task<IReadOnlyList<PushSendResult>> SendAsync(
        IReadOnlyCollection<string> tokens,
        PushMessage message,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PushSendResult>(tokens.Count);
        if (tokens.Count == 0) return results;

        foreach (var chunk in tokens.Chunk(MaxTokensPerRequest))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var multicast = new MulticastMessage
            {
                Tokens = chunk.ToList(),
                Data = new Dictionary<string, string>(message.Data),

                Android = new AndroidConfig
                {
                    // High priority so a data message is delivered promptly even
                    // when the device is in Doze (subject to the user's battery
                    // optimisation settings — see docs/PUSH_NOTIFICATIONS.md).
                    Priority = Priority.High,
                    TimeToLive = message.TimeToLive,
                    CollapseKey = message.CollapseKey
                },

                Apns = new ApnsConfig
                {
                    Aps = new Aps
                    {
                        ContentAvailable = true,
                        Sound = "default"
                    }
                }
            };

            BatchResponse? response = null;
            try
            {
                response = await _messaging.SendEachForMulticastAsync(multicast, cancellationToken);
            }
            catch (FirebaseMessagingException ex)
            {
                // Whole-batch failure (bad credentials, quota, outage). Every
                // token in this chunk gets a transient result; nothing is pruned.
                _logger.LogWarning(ex,
                    "FCM multicast failed for {Count} token(s): {Code}",
                    chunk.Length, ex.MessagingErrorCode);

                foreach (var token in chunk)
                {
                    results.Add(new PushSendResult(
                        token, false, false, ex.MessagingErrorCode?.ToString(), ex.Message));
                }

                continue;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected FCM failure for {Count} token(s)", chunk.Length);

                foreach (var token in chunk)
                {
                    results.Add(new PushSendResult(token, false, false, "Unexpected", ex.Message));
                }

                continue;
            }

            for (var i = 0; i < chunk.Length; i++)
            {
                var token = chunk[i];
                var item = i < response.Responses.Count ? response.Responses[i] : null;

                if (item is { IsSuccess: true })
                {
                    results.Add(new PushSendResult(token, true, false, null, null));
                    continue;
                }

                var error = item?.Exception as FirebaseMessagingException;
                var code = error?.MessagingErrorCode;

                results.Add(new PushSendResult(
                    token,
                    false,
                    IsPermanentFailure(code),
                    code?.ToString(),
                    error?.Message ?? item?.Exception?.Message));
            }
        }

        return results;
    }

    /// <summary>
    /// These codes mean the token will never work again, so the row is
    /// deactivated. Everything else (Unavailable, Internal, QuotaExceeded,
    /// ThirdPartyAuthError, unknown) is transient and only increments a counter.
    /// </summary>
    private static bool IsPermanentFailure(MessagingErrorCode? code) =>
        code is MessagingErrorCode.Unregistered
             or MessagingErrorCode.InvalidArgument
             or MessagingErrorCode.SenderIdMismatch;
}

/// <summary>
/// Used when no service-account credentials are configured. It deliberately
/// sends nothing and logs once per message: the API must remain fully usable
/// (assignments, attendance, group arrival, every existing screen) without
/// Firebase, and a developer must never see a "push sent" claim that is false.
/// </summary>
public sealed class DisabledPushSender : IPushSender
{
    private readonly ILogger<DisabledPushSender> _logger;

    public DisabledPushSender(ILogger<DisabledPushSender> logger) => _logger = logger;

    public bool IsConfigured => false;

    public string ProviderName => "disabled";

    public Task<IReadOnlyList<PushSendResult>> SendAsync(
        IReadOnlyCollection<string> tokens,
        PushMessage message,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Push disabled (no Firebase credentials configured); {Count} device(s) not notified.",
            tokens.Count);

        IReadOnlyList<PushSendResult> results = tokens
            .Select(t => new PushSendResult(t, false, false, "PushDisabled", "No Firebase credentials configured."))
            .ToList();

        return Task.FromResult(results);
    }
}