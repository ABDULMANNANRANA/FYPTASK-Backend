using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TODOLISTAPI.Models;

// Project convention (see Services/*.cs): disambiguate the model called Task.
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

/// <summary>Shape returned to the client when a device registers.</summary>
public sealed record DeviceRegistrationResult(int Id, string Token, string Platform, bool IsActive);

/// <summary>
/// ============================================================
/// PUSH NOTIFICATION SERVICE — the one reusable entry point
/// ============================================================
///
/// Responsibilities
///   1. Register / refresh / deactivate a device token for the
///      authenticated user (multiple devices supported).
///   2. Turn a stored Notification row into one push per device.
///   3. Prune tokens FCM reports as permanently dead.
///   4. Never throw into a caller: a push failure must not fail a
///      task, an assignment or an attendance check-in.
///
/// WHAT IS PUSHED
///   The existing Notification table is the source of truth, so every
///   notification the app already produces automatically gains a push
///   (assignment offers, accepts/declines, reassignment, timeout,
///   group arrival, geofence arrival, attendance, mentions, comments,
///   dependency unblocking). No new notification types are invented
///   and no existing message text is changed — the title is derived
///   from Notification.Type, the body is the existing Message.
///
/// IDEMPOTENCY / DUPLICATES
///   Every payload carries notificationId. The client keeps a single
///   "highest notification id shown" cursor that BOTH the FCM handler
///   and the 15 s polling watcher advance, so a notification shown by
///   push is not re-alerted by polling and vice versa. The
///   collapse key also merges repeated pushes for the same
///   event+task while the first is still undelivered.
/// ============================================================
public sealed class PushNotificationService
{
    private readonly TodoSmartAlertsContext _db;
    private readonly IPushSender _sender;
    private readonly ILogger<PushNotificationService> _logger;

    /// <summary>Tokens untouched for this long are treated as stale during registration sweeps.</summary>
    private static readonly TimeSpan TokenIdleLimit = TimeSpan.FromDays(120);

    public PushNotificationService(
        TodoSmartAlertsContext db,
        IPushSender sender,
        ILogger<PushNotificationService> logger)
    {
        _db = db;
        _sender = sender;
        _logger = logger;
    }

    public bool IsConfigured => _sender.IsConfigured;

    public string ProviderName => _sender.ProviderName;

    // ============================================================
    // DEVICE REGISTRATION
    // ============================================================

    /// <summary>
    /// Upsert by token. A token belongs to an app install, not an account, so
    /// if it is already known under a different user the row is reassigned:
    /// that is exactly what "signed out of A, signed in as B on the same
    /// phone" looks like, and it prevents A's alerts arriving on B's phone.
    /// </summary>
    public async Task<DeviceRegistrationResult> RegisterDeviceAsync(
        int userId,
        string token,
        string? platform,
        string? deviceId,
        string? appVersion,
        CancellationToken cancellationToken = default)
    {
        token = (token ?? string.Empty).Trim();

        if (token.Length == 0)
        {
            throw new ArgumentException("A device token is required.", nameof(token));
        }

        // FCM tokens are ~150-200 chars; cap generously to fit the column.
        if (token.Length > 255)
        {
            token = token.Substring(0, 255);
        }

        var now = AppClock.UtcNow;
        var normalisedPlatform = string.IsNullOrWhiteSpace(platform)
            ? "android"
            : platform.Trim().ToLowerInvariant();

        if (normalisedPlatform.Length > 20) normalisedPlatform = normalisedPlatform.Substring(0, 20);

        var row = await _db.DeviceTokens
            .FirstOrDefaultAsync(t => t.Token == token, cancellationToken);

        if (row == null)
        {
            row = new DeviceToken
            {
                UserId = userId,
                Token = token,
                Platform = normalisedPlatform,
                DeviceId = Trim(deviceId, 128),
                AppVersion = Trim(appVersion, 64),
                IsActive = true,
                FailureCount = 0,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                LastSeenAtUtc = now
            };

            _db.DeviceTokens.Add(row);
        }
        else
        {
            if (row.UserId != userId)
            {
                _logger.LogInformation(
                    "FCM token reassigned from user {OldUser} to user {NewUser} (same device, account switch).",
                    row.UserId, userId);

                row.UserId = userId;
                row.FailureCount = 0;
                row.LastError = null;
            }

            row.Platform = normalisedPlatform;
            row.DeviceId = Trim(deviceId, 128) ?? row.DeviceId;
            row.AppVersion = Trim(appVersion, 64) ?? row.AppVersion;
            row.IsActive = true;
            row.UpdatedAtUtc = now;
            row.LastSeenAtUtc = now;
        }

        await _db.SaveChangesAsync(cancellationToken);

        return new DeviceRegistrationResult(row.Id, row.Token, row.Platform, row.IsActive);
    }

    /// <summary>Called on sign-out, or when FCM rotates the token on the client.</summary>
    public async Task<bool> UnregisterDeviceAsync(
        int userId,
        string token,
        CancellationToken cancellationToken = default)
    {
        token = (token ?? string.Empty).Trim();
        if (token.Length == 0) return false;

        var row = await _db.DeviceTokens
            .FirstOrDefaultAsync(t => t.Token == token && t.UserId == userId, cancellationToken);

        if (row == null) return false;

        row.IsActive = false;
        row.UpdatedAtUtc = AppClock.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);

        return true;
    }

    public async Task<List<DeviceRegistrationResult>> ListDevicesAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.DeviceTokens
            .AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.LastSeenAtUtc)
            .Select(t => new DeviceRegistrationResult(t.Id, "…" + t.Token.Substring(Math.Max(0, t.Token.Length - 6)), t.Platform, t.IsActive))
            .ToListAsync(cancellationToken);
    }

    // ============================================================
    // DELIVERY
    // ============================================================

    /// <summary>
    /// Pushes one stored Notification row to every active device of its
    /// recipient. Returns how many devices accepted the message.
    /// </summary>
    public async Task<int> SendForNotificationAsync(
        int notificationId,
        CancellationToken cancellationToken = default)
    {
        if (!_sender.IsConfigured) return 0;

        try
        {
            // Re-read: the row may belong to a transaction that rolled back
            // after the interceptor queued it, in which case there is nothing
            // to deliver and no phantom alert is sent.
            var notification = await _db.Notifications
                .AsNoTracking()
                .Include(n => n.Task)
                .FirstOrDefaultAsync(n => n.Id == notificationId, cancellationToken);

            if (notification == null) return 0;

            var tokens = await _db.DeviceTokens
                .Where(t => t.UserId == notification.UserId && t.IsActive)
                .Select(t => new { t.Id, t.Token })
                .ToListAsync(cancellationToken);

            if (tokens.Count == 0) return 0;

            var data = BuildPayload(notification);
            var message = new PushMessage(
                data,
                CollapseKey: $"n-{notification.Id}",
                TimeToLive: TimeSpan.FromHours(6));

            var results = await _sender.SendAsync(
                tokens.Select(t => t.Token).ToList(), message, cancellationToken);

            await ApplyResultsAsync(tokens.ToDictionary(t => t.Token, t => t.Id), results, cancellationToken);

            var delivered = results.Count(r => r.Success);

            if (delivered > 0)
            {
                _logger.LogInformation(
                    "Pushed notification {NotificationId} ({Type}) to {Delivered}/{Total} device(s).",
                    notification.Id, notification.Type, delivered, tokens.Count);
            }

            return delivered;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never propagate: the caller is a background worker, and the
            // notification row is already safely committed.
            _logger.LogError(ex, "Push failed for notification {NotificationId}.", notificationId);
            return 0;
        }
    }

    /// <summary>Payload contract shared with the React Native client (src/services/push.js).</summary>
    private Dictionary<string, string> BuildPayload(Notification notification)
    {
        var title = TitleFor(notification.Type);

        var data = new Dictionary<string, string>
        {
            ["notificationId"] = notification.Id.ToString(CultureInfo.InvariantCulture),
            ["type"] = notification.Type ?? string.Empty,
            ["title"] = title,
            ["body"] = notification.Message ?? string.Empty,
            // Timestamps travel as UTC ISO-8601; the phone converts to PKT for display.
            ["sentAtUtc"] = DateTime.SpecifyKind(notification.SentAt, DateTimeKind.Utc)
                .ToString("O", CultureInfo.InvariantCulture)
        };

        if (notification.TaskId.HasValue)
        {
            data["taskId"] = notification.TaskId.Value.ToString(CultureInfo.InvariantCulture);
            data["taskTitle"] = notification.Task?.Title ?? string.Empty;
        }

        if (notification.AttendanceSessionId.HasValue)
        {
            data["attendanceSessionId"] = notification.AttendanceSessionId.Value
                .ToString(CultureInfo.InvariantCulture);
        }

        return data;
    }

    /// <summary>
    /// Only presentation lives here. The message body is always the existing
    /// Notification.Message, so no user-visible wording changes.
    /// </summary>
    private static string TitleFor(string? type) => type switch
    {
        "TaskAssignmentOffer" => "New task offered to you",
        "TaskAssignmentExhausted" => "No member could take this task",
        "TaskAssigned" => "Task assigned",
        "TaskCreated" => "New task",
        "TaskDone" => "Task completed",
        "TaskPicked" => "Task picked up",
        "TaskIgnored" => "Task skipped",
        "TaskUnblocked" => "Task unblocked",
        "Mention" => "You were mentioned",
        "GroupArrived" or "DemoGroupArrived" => "Everyone has arrived",
        "GeofenceArrival" => "You are at your saved place",
        var t when t != null && t.StartsWith("Attendance", StringComparison.Ordinal) => "Attendance",
        _ => "TodoSmartAlerts"
    };

    private async Task ApplyResultsAsync(
        Dictionary<string, int> tokenIds,
        IReadOnlyList<PushSendResult> results,
        CancellationToken cancellationToken)
    {
        if (results.Count == 0) return;

        var now = AppClock.UtcNow;
        var dirty = false;

        foreach (var result in results)
        {
            if (!tokenIds.TryGetValue(result.Token, out var id)) continue;

            var row = await _db.DeviceTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
            if (row == null) continue;

            row.UpdatedAtUtc = now;

            if (result.Success)
            {
                row.FailureCount = 0;
                row.LastError = null;
                dirty = true;
                continue;
            }

            if (result.IsPermanentFailure)
            {
                // Uninstalled / data cleared / token rotated: stop sending.
                row.IsActive = false;
                row.LastError = Trim($"{result.ErrorCode}: {result.ErrorMessage}", 300);
                dirty = true;

                _logger.LogInformation(
                    "Deactivated dead FCM token for user {UserId} ({Code}).", row.UserId, result.ErrorCode);

                continue;
            }

            row.FailureCount += 1;
            row.LastError = Trim($"{result.ErrorCode}: {result.ErrorMessage}", 300);

            // Give up on a token that has failed transiently many times in a row
            // (e.g. an app uninstalled while offline, so FCM never says UNREGISTERED).
            if (row.FailureCount >= 20)
            {
                row.IsActive = false;
            }

            dirty = true;
        }

        if (dirty) await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Housekeeping used by the worker: drops tokens idle for months.</summary>
    public async Task<int> DeactivateIdleTokensAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = AppClock.UtcNow - TokenIdleLimit;

        return await _db.DeviceTokens
            .Where(t => t.IsActive && t.LastSeenAtUtc < cutoff)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.IsActive, false)
                .SetProperty(t => t.UpdatedAtUtc, AppClock.UtcNow), cancellationToken);
    }

    private static string? Trim(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return value.Length <= max ? value : value.Substring(0, max);
    }
}