using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TODOLISTAPI.Services;

/// <summary>
/// Drains <see cref="NotificationPushQueue"/> and hands each notification id to
/// <see cref="PushNotificationService"/>, in its own DbContext scope.
///
/// Design mirrors the existing background services in this project
/// (TaskExpiryService, AttendanceSessionFinalizer, TaskAssignmentTimeoutService):
/// a fresh scope per unit of work, bounded work, and nothing ever escapes
/// the loop.
///
/// When Firebase is not configured the worker still runs but the sender is a
/// no-op, so behaviour is byte-for-byte what the app did before FCM: the
/// database row is written and the client's polling watcher picks it up.
/// </summary>
public sealed class NotificationPushWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<NotificationPushWorker> _logger;

    /// <summary>How often idle-token housekeeping runs. Push delivery is event-driven.</summary>
    private static readonly TimeSpan HousekeepingInterval = TimeSpan.FromHours(12);

    private DateTime _lastHousekeepingUtc = DateTime.MinValue;

    public NotificationPushWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<NotificationPushWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Small startup delay so the API is accepting requests before any push
        // work begins (mirrors the other hosted services in this project).
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var notificationId = await NotificationPushQueue.Reader.ReadAsync(stoppingToken);

                using var scope = _scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<PushNotificationService>();

                await service.SendForNotificationAsync(notificationId, stoppingToken);

                if (AppClock.UtcNow - _lastHousekeepingUtc > HousekeepingInterval)
                {
                    _lastHousekeepingUtc = AppClock.UtcNow;

                    var dropped = await service.DeactivateIdleTokensAsync(stoppingToken);

                    if (dropped > 0)
                    {
                        _logger.LogInformation("Deactivated {Count} idle FCM device token(s).", dropped);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Graceful shutdown.
                break;
            }
            catch (Exception ex)
            {
                // A bad token or a Firebase outage must never kill the worker;
                // without this loop the app would silently stop pushing until
                // the next restart.
                _logger.LogError(ex, "NotificationPushWorker iteration failed.");

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}