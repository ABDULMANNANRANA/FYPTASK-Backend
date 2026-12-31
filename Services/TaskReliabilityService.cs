using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Services;

// ============================================================
// TASK RELIABILITY ANALYSIS  (rule-based, no AI/ML)
// ------------------------------------------------------------
// Gives a task creator a transparent, historical reliability signal
// about a member BEFORE they assign/forward a task to them. Built
// entirely from existing status fields and existing tables — no new
// tracking system, no new "responsibility" column, no AI/ML/external
// service of any kind. Every number here can be reproduced by hand
// from the Tasks / ForwardedTasks / TaskAssignmentRequests tables.
//
// WHERE THE EVIDENCE COMES FROM (see the three source sets below) —
// this mapping was decided by reading the existing codebase, not by
// inventing a parallel system:
//
//   A) DIRECT ASSIGNMENT — Tasks.AssignedTo == memberId AND
//      Tasks.CreatedBy != memberId. This is every task someone else
//      handed to this member directly: a personal "assign to a
//      contact" task (AddTaskForm recipient.type === 'contact'), a
//      group task that Feature 8 (nearest-member) ultimately assigned
//      to them (TaskAssignmentService.AcceptAsync sets AssignedTo),
//      or any other direct assignment. Task.Status (Done/Completed,
//      Ignored, Expired, Cancelled, Pending, ...) is the ONLY signal
//      used — read straight off the row, nothing re-derived.
//
//   B) FORWARDED-COPY TASKS — a task "forwarded" to someone
//      (ManagmentController.ForwardTask) is implemented as a brand
//      new Task row with CreatedBy == AssignedTo == recipientUserId
//      (so it behaves exactly like a self-created task from then on),
//      plus a ForwardedTasks row pairing {OriginalTaskId = copy.Id,
//      ForwardedTo = recipientUserId}. That second row is how this
//      service finds "the copy that represents what I forwarded to
//      this member" and reads ITS Status the same way as (A).
//
//   C) FEATURE-8 OFFERS THAT NEVER BECAME AN ASSIGNMENT —
//      TaskAssignmentRequests rows offered to this member whose
//      RequestStatus is Declined (explicit rejection) or TimedOut (no
//      response inside the existing response-deadline window — the
//      app's own, pre-existing definition of "ignored", enforced by
//      TaskAssignmentService.SweepAsync). An Accepted offer is NOT
//      counted again here — it already shows up in (A) once the task
//      acquired AssignedTo == memberId, and double-counting a single
//      task is exactly what the spec forbids. Pending/Cancelled offers
//      are excluded (unresolved / not the member's doing).
//
//   D) GROUP-ARRIVAL REQUIRED-MEMBER HISTORY — TaskRequiredMembers
//      rows for this member (an arrival task's "must physically turn
//      up" roster — GroupArrivalController/Service's own table), on a
//      task someone else created. Arrival tasks never set Tasks.
//      AssignedTo to an individual (PickTask explicitly refuses
//      arrival tasks, and Feature 8 refuses them too), so without this
//      source every group-arrival task was invisible to reliability —
//      a real gap, since it's the app's main "everyone is jointly
//      responsible" task type.
//
//      Classified from evidence already on the member's own row, never
//      from the whole task's shared outcome:
//        - Task.Status is Done/Completed -> Completed for EVERY
//          required member. The app only lets a creator mark an
//          arrival task Done once every required member satisfied
//          their stage (see GroupArrivalScreen/AlarmScreen's
//          canCompleteTask gate), so this is already evidence that
//          THIS member did their part too.
//        - Task.Status is Expired -> look at THIS member's own sticky
//          flag (HasReachedDestination if a destination stage was
//          configured, else HasArrived for the monitoring-radius-only
//          case). If it's true, this member personally fulfilled their
//          half of the task even though the group as a whole missed
//          the deadline (someone else's required flag was false) —
//          crediting that as THIS member's failure would be an
//          assumption with no database evidence behind it, so it is
//          excluded rather than counted as Expired. Only a member
//          whose own flag is still false when the task expired is
//          counted as Expired.
//        - Anything else (Pending/Cancelled) -> excluded, same as A/B/C.
//
// Sets (A)/(B)/(C)/(D) can never overlap: arrival tasks never acquire
// AssignedTo (ruling out A), are never forwarded (a forwarded copy is
// always a plain non-group, non-arrival task — ruling out B), and are
// refused outright by Feature 8 (ruling out C) — so a single task can
// only ever be evidence through exactly one of these four paths.
//
// CANCELLED TASKS NEVER COUNT AGAINST ANYONE (spec, verbatim). A
// Cancelled Task.Status is simply not one of the four classified
// buckets below, so it silently drops out of both the numerator and
// the denominator — not explicitly filtered, just never matched.
// Same for Pending/any other open status: excluded by omission.
// ============================================================
public sealed class TaskReliabilityService
{
    public const string CategoryExcellent = "Excellent";
    public const string CategoryGood = "Good";
    public const string CategoryAverage = "Average";
    public const string CategoryLow = "Low";
    public const string CategoryNotEnoughData = "NotEnoughData";

    private readonly IConfiguration _configuration;

    public TaskReliabilityService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    // ---- configurable thresholds (appsettings: TaskReliability:*) ----
    // One place, reused everywhere a category is decided — never
    // duplicated/hardcoded elsewhere in the app, per the spec.
    public double ExcellentThreshold =>
        _configuration.GetValue<double?>("TaskReliability:ExcellentThreshold") ?? 90d;

    public double GoodThreshold =>
        _configuration.GetValue<double?>("TaskReliability:GoodThreshold") ?? 75d;

    public double AverageThreshold =>
        _configuration.GetValue<double?>("TaskReliability:AverageThreshold") ?? 50d;

    /// <summary>Fewer than this many eligible tasks => "Not Enough Data" instead of a score.</summary>
    public int MinEligibleTasksForScore =>
        _configuration.GetValue<int?>("TaskReliability:MinEligibleTasksForScore") ?? 3;

    public sealed record TaskReliabilityResult(
        int UserId,
        int TotalEligibleTasks,
        int CompletedTasks,
        int RejectedTasks,
        int IgnoredTasks,
        int ExpiredTasks,
        double? CompletionRate,
        string ReliabilityCategory,
        string Recommendation);

    private static readonly string[] CompletedStatuses = { "Done", "Completed" };

    public async Task<TaskReliabilityResult> ComputeAsync(
        TodoSmartAlertsContext db, int userId, CancellationToken ct = default)
    {
        // ---- (A) direct assignments ----
        var directStatuses = await db.Tasks.AsNoTracking()
            .Where(t => t.AssignedTo == userId && t.CreatedBy != userId)
            .Select(t => t.Status)
            .ToListAsync(ct);

        // ---- (B) forwarded-copy tasks ----
        var forwardedCopyIds = await db.ForwardedTasks.AsNoTracking()
            .Where(f => f.ForwardedTo == userId)
            .Select(f => f.OriginalTaskId)
            .Distinct()
            .ToListAsync(ct);

        var forwardedStatuses = forwardedCopyIds.Count == 0
            ? new List<string>()
            : await db.Tasks.AsNoTracking()
                .Where(t => forwardedCopyIds.Contains(t.Id) &&
                            t.CreatedBy == userId && t.AssignedTo == userId)
                .Select(t => t.Status)
                .ToListAsync(ct);

        // ---- (C) Feature-8 offers that never became an assignment ----
        var unresolvedOfferStatuses = await db.TaskAssignmentRequests.AsNoTracking()
            .Where(r => r.OfferedToUserId == userId &&
                        (r.RequestStatus == TaskAssignmentService.RequestDeclined ||
                         r.RequestStatus == TaskAssignmentService.RequestTimedOut))
            .Select(r => r.RequestStatus)
            .ToListAsync(ct);

        // ---- (D) group-arrival required-member history ----
        var requiredMemberRows = await db.TaskRequiredMembers.AsNoTracking()
            .Where(rm => rm.UserId == userId)
            .Join(db.Tasks.AsNoTracking(), rm => rm.TaskId, t => t.Id,
                (rm, t) => new { t.Status, t.CreatedBy, t.DestinationLatitude, rm.HasArrived, rm.HasReachedDestination })
            .Where(x => x.CreatedBy != userId)
            .ToListAsync(ct);

        int completed = 0, rejected = 0, ignored = 0, expired = 0;

        void ClassifyTask(string? status)
        {
            if (status == null) return;

            if (CompletedStatuses.Contains(status, StringComparer.OrdinalIgnoreCase)) completed++;
            else if (string.Equals(status, "Ignored", StringComparison.OrdinalIgnoreCase)) ignored++;
            else if (string.Equals(status, "Expired", StringComparison.OrdinalIgnoreCase)) expired++;
            // Cancelled, Pending, or any other open status: excluded entirely
            // (not evidence either way) — never counted, by design.
        }

        foreach (var status in directStatuses) ClassifyTask(status);
        foreach (var status in forwardedStatuses) ClassifyTask(status);

        foreach (var status in unresolvedOfferStatuses)
        {
            if (status == TaskAssignmentService.RequestDeclined) rejected++;
            else if (status == TaskAssignmentService.RequestTimedOut) ignored++;
        }

        foreach (var row in requiredMemberRows)
        {
            if (CompletedStatuses.Contains(row.Status, StringComparer.OrdinalIgnoreCase))
            {
                completed++;
            }
            else if (string.Equals(row.Status, "Expired", StringComparison.OrdinalIgnoreCase))
            {
                var fulfilledOwnPart = row.DestinationLatitude.HasValue ? row.HasReachedDestination : row.HasArrived;
                if (!fulfilledOwnPart) expired++;
                // else: this member personally showed up/reached the
                // destination — excluded rather than blamed for a
                // group failure that the evidence says wasn't theirs.
            }
            // Cancelled, Pending, or any other open status: excluded entirely.
        }

        var total = completed + rejected + ignored + expired;

        if (total < MinEligibleTasksForScore)
        {
            return new TaskReliabilityResult(
                userId, total, completed, rejected, ignored, expired,
                CompletionRate: null,
                ReliabilityCategory: CategoryNotEnoughData,
                Recommendation: "This member does not yet have enough task history to generate a reliability score. " +
                                "Proceed based on your own judgment.");
        }

        var rate = Math.Round(completed * 100.0 / total, 1);
        var category = CategoryFor(rate);

        return new TaskReliabilityResult(
            userId, total, completed, rejected, ignored, expired,
            CompletionRate: rate,
            ReliabilityCategory: category,
            Recommendation: RecommendationFor(category, rate));
    }

    public string CategoryFor(double completionRate)
    {
        if (completionRate >= ExcellentThreshold) return CategoryExcellent;
        if (completionRate >= GoodThreshold) return CategoryGood;
        if (completionRate >= AverageThreshold) return CategoryAverage;
        return CategoryLow;
    }

    // Neutral, non-judgemental language throughout (spec, verbatim):
    // a low rate is a historical indicator, not a character judgement.
    private static string RecommendationFor(string category, double rate) => category switch
    {
        CategoryExcellent =>
            $"This member has a strong history of completing assigned tasks ({rate:0.#}% completion rate).",
        CategoryGood =>
            $"This member generally completes assigned tasks ({rate:0.#}% completion rate), with occasional misses.",
        CategoryAverage =>
            $"This member has completed about half of their assigned tasks ({rate:0.#}% completion rate). " +
            "You may want to confirm availability before assigning time-critical work.",
        CategoryLow =>
            $"This member's historical completion rate is low ({rate:0.#}%). " +
            "Consider checking their availability, or choosing another member for this task.",
        _ => "No recommendation available.",
    };
}
