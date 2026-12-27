using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TODOLISTAPI.Services;

/// <summary>
/// ============================================================
/// TASK ASSIGNMENT TIMEOUT SERVICE (Feature 8, spec §6)
/// ============================================================
///
/// Backend authority for response deadlines. The React Native app
/// shows a countdown, but the SERVER decides expiry:
///
///   - Response deadlines are persisted in TaskAssignmentRequests
///     (SQL Server), so pending offers survive app closures AND
///     backend restarts.
///   - Every sweep (default 15s, configurable) marks pending
///     requests whose deadline passed as TimedOut — exactly once,
///     via the conditional updates in TaskAssignmentService —
///     and advances the offer to the NEXT nearest eligible member.
///   - The same sweep cancels processes whose task was manually
///     assigned, completed, or lost its group while offers were out.
///
/// Mirrors TaskExpiryService / AttendanceSessionFinalizer:
/// never throws out of the loop, bounded work per pass, and a
/// fresh DbContext scope per pass.
/// </summary>
public sealed class TaskAssignmentTimeoutService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<TaskAssignmentTimeoutService> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(10);

    private TimeSpan SweepInterval =>
        TimeSpan.FromSeconds(Math.Clamp(
            configuration.GetValue<int?>("TaskAssignment:SweepIntervalSeconds") ?? 15, 5, 300));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await RunSafelyAsync(stoppingToken);

        using var timer = new PeriodicTimer(SweepInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunSafelyAsync(stoppingToken);
        }
    }

    private async Task RunSafelyAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<TaskAssignmentService>();

            var moved = await service.SweepAsync(stoppingToken);
            if (moved > 0)
            {
                logger.LogInformation(
                    "TaskAssignmentTimeoutService processed {Count} assignment change(s).",
                    moved);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "TaskAssignmentTimeoutService failed during sweep.");
        }
    }
}