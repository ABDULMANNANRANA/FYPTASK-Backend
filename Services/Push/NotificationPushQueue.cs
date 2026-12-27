using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TODOLISTAPI.Models;

// Project convention (see Services/*.cs): disambiguate the model called Task.
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

/// <summary>
/// In-process queue of Notification ids waiting to be pushed.
///
/// Why a queue instead of sending inside the request:
///   * the HTTP response must not wait on Google,
///   * push failures must never fail a task creation or an assignment,
///   * and a burst (a group of 30 members being notified at once) must not
///     open 30 concurrent calls to FCM.
///
/// Bounded with DropOldest: if the process is somehow flooded, the newest
/// notifications survive and only in-app delivery is affected — the database
/// row (the real source of truth) is always already committed.
/// </summary>
public static class NotificationPushQueue
{
    private const int Capacity = 2000;

    private static readonly Channel<int> Channel = System.Threading.Channels.Channel.CreateBounded<int>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    public static ChannelReader<int> Reader => Channel.Reader;

    public static void Publish(int notificationId)
    {
        if (notificationId > 0) Channel.Writer.TryWrite(notificationId);
    }

    public static void PublishRange(IEnumerable<int> notificationIds)
    {
        foreach (var id in notificationIds) Publish(id);
    }
}

/// <summary>
/// ============================================================
/// NOTIFICATION PUSH INTERCEPTOR
/// ============================================================
///
/// The app creates Notification rows in 15 different places (assignment,
/// group arrival, attendance, dependencies, recurrence, mentions, comments,
/// snooze...). Rather than editing all of them — which is how a
/// notification silently stops being pushed six months from now — this
/// interceptor observes the DbContext and queues every Notification row that
/// is actually INSERTED, wherever it came from.
///
/// Sequence:
///   SavingChanges   -> remember which Notification entities are Added
///   SavedChanges    -> they now have Ids, so queue those Ids for delivery
///
/// The entity list is held in a ConditionalWeakTable keyed by the DbContext
/// instance: no shared mutable state between concurrent requests, and no
/// lifecycle changes to the scaffolded model.
///
/// A notification added inside a transaction that later rolls back is queued
/// anyway; NotificationPushService re-reads the row before sending and skips
/// it when it no longer exists, so a rollback can never produce a push.
/// ============================================================
public sealed class NotificationPushInterceptor : SaveChangesInterceptor
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbContext, List<Notification>>
        Pending = new();

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Capture(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Flush(eventData.Context, result);
        return base.SavedChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Flush(eventData.Context, result);
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context != null) Pending.Remove(eventData.Context);
        base.SaveChangesFailed(eventData);
    }

    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context != null) Pending.Remove(eventData.Context);
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    private static void Capture(DbContext? context)
    {
        if (context == null) return;

        List<Notification>? added = null;

        foreach (var entry in context.ChangeTracker.Entries<Notification>())
        {
            if (entry.State != EntityState.Added) continue;

            added ??= new List<Notification>();
            added.Add(entry.Entity);
        }

        if (added is { Count: > 0 }) Pending.AddOrUpdate(context, added);
    }

    private static void Flush(DbContext? context, int result)
    {
        if (context == null || result <= 0) return;

        if (!Pending.TryGetValue(context, out var notifications)) return;

        Pending.Remove(context);

        foreach (var notification in notifications)
        {
            // Id is populated by EF immediately after the INSERT.
            NotificationPushQueue.Publish(notification.Id);
        }
    }
}