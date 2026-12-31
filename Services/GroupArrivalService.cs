using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

// ============================================================
// GROUP ARRIVAL SERVICE
// ------------------------------------------------------------
// The single place that decides whether a member has arrived and
// whether the group is complete.
//
// WHY THIS IS SERVER-SIDE
// The client sends its GPS fix and nothing else. It cannot send
// "I have arrived", and it certainly cannot send "everyone has
// arrived". Everything below is computed from coordinates the
// server received, against a destination the server stored, using
// a radius the server validated. A modified app cannot fake the
// AllArrived state; the worst it can do is lie about its own
// position, which is outside the threat model of any geofencing
// feature.
//
// CONCURRENCY
// Two members can cross the fence within the same millisecond.
// Both requests would then read "all arrived = true" and both
// would try to notify. The guard is a CONDITIONAL UPDATE
// (ExecuteUpdateAsync ... WHERE ArrivalNotified = 0) whose
// affected-row count is checked. SQL Server serialises those
// updates on the row, so exactly one request sees 1 row affected
// and owns the notification. The other sees 0 and stays silent.
// ============================================================

public static class GroupArrival
{
    /// <summary>Status values stored in Tasks.GroupArrivalStatus.</summary>
    public const string Waiting = "WaitingForMembers";
    public const string AllArrived = "AllArrived";
    public const string Cancelled = "Cancelled";

    /// <summary>Notification.Type written for the final alert.</summary>
    public const string NotificationType = "GroupArrived";

    public const int DefaultRadiusMeters = 200;

    public const int MinRadiusMeters = 10;
    public const int MaxRadiusMeters = 100_000;

    // ------------------------------------------------------------
    // BUILDING / FLOOR / DESTINATION STAGES
    // ------------------------------------------------------------
    /// <summary>Notification.Type written for the second, stricter alert.</summary>
    public const string DestinationNotificationType = "GroupDestinationArrived";

    public const int DefaultBuildingRadiusMeters = 50;
    public const int DefaultDestinationRadiusMeters = 25;

    public const int MinStageRadiusMeters = 5;
    public const int MaxStageRadiusMeters = 1_000;

    /// <summary>
    /// Consecutive "inside the destination fence" readings required before
    /// HasReachedDestination latches — the false-positive guard the
    /// monitoring radius deliberately does not have (that one is, and stays,
    /// a single reading).
    /// </summary>
    public const int DestinationConsecutiveReadingsRequired = 3;

    /// <summary>Assumed floor-to-floor height, for the best-effort floor estimate.</summary>
    public const double MetersPerFloor = 3.0;

    /// <summary>
    /// An altitude reading whose accuracy is worse than this is not trusted
    /// for floor estimation — the estimate simply stays "Floor Unknown".
    /// </summary>
    public const double MaxTrustedAltitudeAccuracyMeters = 15.0;
}

/// <summary>
/// Pure result of evaluating one GPS reading against a task's building and
/// destination geofences. Carries no side effects — the caller (real-GPS
/// path or demo-trip path) applies the result to whichever row (
/// TaskRequiredMember or TaskDemoTripMember) it owns. This is what lets both
/// paths share the exact same business rules.
/// </summary>
public sealed record StageEvaluation(
    bool HasReachedBuilding,
    bool BuildingJustReached,
    double? DistanceToBuildingMeters,
    decimal? BuildingAltitudeToLatch,
    bool HasReachedDestination,
    bool DestinationJustReached,
    int DestinationConsecutiveInsideCount,
    double? DistanceToDestinationMeters,
    bool FloorKnown,
    int? FloorEstimate);

/// <summary>
/// Result of a location update, so the endpoint can return the same
/// shape the arrival screen already shows without a second query.
/// </summary>
public sealed record ArrivalUpdateResult(
    bool MemberArrived,
    double DistanceMeters,
    int ArrivedCount,
    int RequiredCount,
    bool AllArrived,
    bool NotificationSent,
    string GroupArrivalStatus,
    bool HasBuildingStage,
    bool HasReachedBuilding,
    double? DistanceToBuildingMeters,
    bool HasDestinationStage,
    bool HasReachedDestination,
    double? DistanceToDestinationMeters,
    int DestinationArrivedCount,
    bool AllReachedDestination,
    bool DestinationNotificationSent,
    bool FloorKnown,
    int? FloorEstimate);

public sealed class GroupArrivalService(TodoSmartAlertsContext db, ILogger<GroupArrivalService> logger)
{
    // ------------------------------------------------------------
    // HAVERSINE
    // ------------------------------------------------------------
    // Great-circle distance on a spherical Earth. Sufficient accuracy
    // for a 200 m fence: the spherical model is off by under 0.5%
    // anywhere on land, i.e. ~1 m at this scale, which is well inside
    // consumer GPS error (5–20 m). Vincenty's formulae would be more
    // precise and entirely pointless here.
    //
    // 6371000 is the MEAN Earth radius in metres. Using 6378 km
    // (equatorial) would inflate distances by ~0.3%.
    // ------------------------------------------------------------
    private const double EarthRadiusMeters = 6_371_000d;

    public static double HaversineMeters(
        double lat1, double lon1, double lat2, double lon2)
    {
        const double toRad = Math.PI / 180d;

        double dLat = (lat2 - lat1) * toRad;
        double dLon = (lon2 - lon1) * toRad;

        double a =
            Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
            Math.Cos(lat1 * toRad) * Math.Cos(lat2 * toRad) *
            Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));

        return EarthRadiusMeters * c;
    }

    // ------------------------------------------------------------
    // STAGE EVALUATION (shared by real GPS and the demo-trip simulation)
    // ------------------------------------------------------------
    /// <summary>
    /// Evaluates ONE reading against the task's building and destination
    /// geofences. Pure — mutates nothing. The monitoring radius (stage 1)
    /// is NOT evaluated here; its existing code in RecordLocationAsync is
    /// untouched and stays exactly as it was before this feature.
    ///
    /// Building (stage 2) is sticky and single-reading, like the monitoring
    /// radius: once inside, it never flips back, and there is no
    /// notification tied to it (status only).
    ///
    /// Destination (stage 4) is sticky too, but gated behind
    /// GroupArrival.DestinationConsecutiveReadingsRequired consecutive
    /// "inside" readings — the false-positive guard the brief asked for.
    ///
    /// Floor (stage 3) is best-effort and never gates anything: it is
    /// reported only when an altitude reading, an altitude-accuracy
    /// reading within MaxTrustedAltitudeAccuracyMeters, and a building
    /// altitude reference (already latched, or latchable from this very
    /// reading) are all present. Otherwise FloorKnown is false — "Floor
    /// Unknown" — never a guess and never a block.
    /// </summary>
    public static StageEvaluation EvaluateStages(
        Models.Task task,
        double latitude,
        double longitude,
        double? accuracyMeters,
        double? altitudeMeters,
        double? altitudeAccuracyMeters,
        bool currentHasReachedBuilding,
        bool currentHasReachedDestination,
        int currentDestinationConsecutiveInsideCount)
    {
        var accuracy = Math.Max(0, accuracyMeters ?? 0);

        // ---- Stage 2: building (status only, sticky, single reading) ----
        bool hasReachedBuilding = currentHasReachedBuilding;
        bool buildingJustReached = false;
        double? distanceToBuilding = null;

        if (task.BuildingLatitude.HasValue && task.BuildingLongitude.HasValue)
        {
            distanceToBuilding = HaversineMeters(
                latitude, longitude,
                (double)task.BuildingLatitude.Value, (double)task.BuildingLongitude.Value);

            if (!hasReachedBuilding && distanceToBuilding.Value + accuracy <= task.BuildingGeofenceRadiusMeters)
            {
                hasReachedBuilding = true;
                buildingJustReached = true;
            }
        }

        // ---- Stage 4: destination (sticky, consecutive-reading gated) ----
        bool hasReachedDestination = currentHasReachedDestination;
        bool destinationJustReached = false;
        int consecutiveInside = currentDestinationConsecutiveInsideCount;
        double? distanceToDestination = null;

        if (task.DestinationLatitude.HasValue && task.DestinationLongitude.HasValue)
        {
            distanceToDestination = HaversineMeters(
                latitude, longitude,
                (double)task.DestinationLatitude.Value, (double)task.DestinationLongitude.Value);

            if (!hasReachedDestination)
            {
                bool insideNow = distanceToDestination.Value + accuracy <= task.DestinationGeofenceRadiusMeters;
                consecutiveInside = insideNow ? consecutiveInside + 1 : 0;

                if (consecutiveInside >= GroupArrival.DestinationConsecutiveReadingsRequired)
                {
                    hasReachedDestination = true;
                    destinationJustReached = true;
                }
            }
            else
            {
                consecutiveInside = GroupArrival.DestinationConsecutiveReadingsRequired;
            }
        }

        // ---- Stage 3: floor estimate (best-effort, never gates anything) ----
        bool trustedAltitude = altitudeMeters.HasValue && altitudeAccuracyMeters.HasValue &&
                                altitudeAccuracyMeters.Value <= GroupArrival.MaxTrustedAltitudeAccuracyMeters;

        decimal? buildingAltitudeToLatch = null;
        if (hasReachedBuilding && !task.BuildingAltitudeMeters.HasValue && trustedAltitude)
        {
            buildingAltitudeToLatch = (decimal)altitudeMeters!.Value;
        }

        double? referenceAltitude = task.BuildingAltitudeMeters.HasValue
            ? (double)task.BuildingAltitudeMeters.Value
            : buildingAltitudeToLatch.HasValue ? (double)buildingAltitudeToLatch.Value : (double?)null;

        bool floorKnown = false;
        int? floorEstimate = null;
        if (referenceAltitude.HasValue && trustedAltitude)
        {
            floorEstimate = (int)Math.Round((altitudeMeters!.Value - referenceAltitude.Value) / GroupArrival.MetersPerFloor);
            floorKnown = true;
        }

        return new StageEvaluation(
            HasReachedBuilding: hasReachedBuilding,
            BuildingJustReached: buildingJustReached,
            DistanceToBuildingMeters: distanceToBuilding,
            BuildingAltitudeToLatch: buildingAltitudeToLatch,
            HasReachedDestination: hasReachedDestination,
            DestinationJustReached: destinationJustReached,
            DestinationConsecutiveInsideCount: consecutiveInside,
            DistanceToDestinationMeters: distanceToDestination,
            FloorKnown: floorKnown,
            FloorEstimate: floorEstimate);
    }

    // ------------------------------------------------------------
    // LOAD + AUTHORISE
    // ------------------------------------------------------------
    /// <summary>
    /// Loads a task that has group-arrival enabled. Returns null when the
    /// task is not a group-arrival task, so the caller can 400/404 without
    /// leaking whether the id exists.
    /// </summary>
    public Task<Models.Task?> FindArrivalTaskAsync(int taskId, CancellationToken ct = default) =>
        db.Tasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

    /// <summary>Is this user on the required list for the task?</summary>
    public Task<bool> IsRequiredMemberAsync(int taskId, int userId, CancellationToken ct = default) =>
        db.TaskRequiredMembers
            .AsNoTracking()
            .AnyAsync(m => m.TaskId == taskId && m.UserId == userId, ct);

    /// <summary>
    /// The creator, or a live member of the task's group, may reset arrival
    /// tracking. Mirrors the permission model used by the rest of the API.
    /// </summary>
    public async Task<bool> CanManageTaskAsync(int taskId, int userId, CancellationToken ct = default)
    {
        var task = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.CreatedBy, t.GroupId })
            .FirstOrDefaultAsync(ct);

        if (task == null)
        {
            return false;
        }

        if (task.CreatedBy == userId)
        {
            return true;
        }

        if (task.GroupId == null)
        {
            return false;
        }

        var nowPkt = AppClock.Now;

        return await db.GroupMembers
            .Where(m => m.GroupId == task.GroupId.Value && m.UserId == userId)
            .WhereLive(nowPkt)
            .AnyAsync(ct);
    }

    // ------------------------------------------------------------
    // RECORD A LOCATION
    // ------------------------------------------------------------
    /// <summary>
    /// Applies one GPS fix from a required member and reports the new
    /// group state. This is the ONLY method that can move a task to
    /// AllArrived.
    ///
    /// Returns null when the task is not active (cancelled / completed),
    /// so the client can stop its watcher instead of polling forever.
    /// </summary>
    public async Task<ArrivalUpdateResult?> RecordLocationAsync(
        int taskId,
        int userId,
        double latitude,
        double longitude,
        double? accuracyMeters,
        double? altitudeMeters = null,
        double? altitudeAccuracyMeters = null,
        CancellationToken ct = default)
    {
        var task = await db.Tasks
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);

        if (task == null || !task.IsGroupArrival)
        {
            return null;
        }

        // A task that is done, cancelled or ignored is no longer tracked.
        // This is where "stop tracking when completed/cancelled" is
        // enforced server-side, whatever the app does.
        if (!IsTrackingActive(task))
        {
            return null;
        }

        if (task.Latitude == null || task.Longitude == null)
        {
            return null;
        }

        var member = await db.TaskRequiredMembers
            .FirstOrDefaultAsync(m => m.TaskId == taskId && m.UserId == userId, ct);

        // Not a required member -> the endpoint turns this into a 403.
        if (member == null)
        {
            return null;
        }

        double distance = HaversineMeters(
            (double)latitude, (double)longitude,
            (double)task.Latitude.Value, (double)task.Longitude.Value);

        // Require the reported accuracy circle to be fully inside before
        // recording arrival. A margin below prevents jitter at departure.
        var accuracy = Math.Max(0, accuracyMeters ?? 0);
        bool inside = distance + accuracy <= task.GeofenceRadiusMeters;

        var nowPkt = AppClock.Now;

        member.LastLatitude = (decimal)latitude;
        member.LastLongitude = (decimal)longitude;
        member.LastAccuracyMeters = accuracyMeters.HasValue ? (decimal)accuracyMeters.Value : null;
        member.LastLocationAt = nowPkt;
        member.LastDistanceMeters = distance;
        member.LastAltitudeMeters = altitudeMeters;
        member.LastAltitudeAccuracyMeters = altitudeAccuracyMeters;

        // ------------------------------------------------
        // STAGES 2-4 — building / floor / destination
        // ------------------------------------------------
        // Shares the exact evaluation used by the demo-trip simulation.
        // No-ops entirely when BuildingLatitude/DestinationLatitude are
        // null, i.e. every arrival task created before this feature.
        var stageEvaluation = EvaluateStages(
            task, latitude, longitude, accuracyMeters, altitudeMeters, altitudeAccuracyMeters,
            member.HasReachedBuilding, member.HasReachedDestination, member.DestinationConsecutiveInsideCount);

        if (stageEvaluation.BuildingAltitudeToLatch.HasValue && !task.BuildingAltitudeMeters.HasValue)
        {
            task.BuildingAltitudeMeters = stageEvaluation.BuildingAltitudeToLatch.Value;
        }

        member.HasReachedBuilding = stageEvaluation.HasReachedBuilding;
        if (stageEvaluation.BuildingJustReached)
        {
            member.BuildingReachedAt = nowPkt;
        }

        member.HasReachedDestination = stageEvaluation.HasReachedDestination;
        if (stageEvaluation.DestinationJustReached)
        {
            member.DestinationArrivedAt = nowPkt;
        }
        member.DestinationConsecutiveInsideCount = stageEvaluation.DestinationConsecutiveInsideCount;

        // Keep the live arrival state current until the task is marked Done.
        // The notification latch below remains set after the first alert, so
        // departures and later re-arrivals update progress without sending
        // repeated alerts for the same cycle.
        if (!string.Equals(task.Status, "Done", StringComparison.OrdinalIgnoreCase))
        {
            if (inside && !member.HasArrived)
            {
                member.HasArrived = true;
                member.LeftLocation = false;
                member.ArrivedAt = nowPkt;
            }
            else if (distance - accuracy > task.GeofenceRadiusMeters + 20 && member.HasArrived)
            {
                // Left before the alert: required by scenario 7.
                member.HasArrived = false;
                member.LeftLocation = true;
                member.ArrivedAt = null;
            }
        }

        await db.SaveChangesAsync(ct);

        int requiredCount = await db.TaskRequiredMembers
            .CountAsync(m => m.TaskId == taskId, ct);

        int arrivedCount = await db.TaskRequiredMembers
            .CountAsync(m => m.TaskId == taskId && m.HasArrived, ct);

        bool allArrived = requiredCount > 0 && arrivedCount == requiredCount;
        bool alertAlreadySent = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => t.ArrivalNotified)
            .SingleAsync(ct);

        if (alertAlreadySent)
        {
            var currentStatus = allArrived ? GroupArrival.AllArrived : GroupArrival.Waiting;
            if (!string.Equals(task.GroupArrivalStatus, currentStatus, StringComparison.OrdinalIgnoreCase))
            {
                task.GroupArrivalStatus = currentStatus;
                task.UpdatedAt = AppClock.Now;
                await db.SaveChangesAsync(ct);
            }
        }

        bool notificationSent = false;

        // ------------------------------------------------
        // THE ONLY PLACE A GROUP CAN BE MARKED COMPLETE
        // ------------------------------------------------
        // Guarded by a conditional UPDATE. If a second member arrived at
        // the same instant, its UPDATE matches 0 rows and it stays quiet.
        if (allArrived && !alertAlreadySent)
        {
            await using var notificationTransaction = await db.Database.BeginTransactionAsync(ct);
            int claimed = await db.Tasks
                .Where(t => t.Id == taskId && !t.ArrivalNotified)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.ArrivalNotified, true)
                    .SetProperty(t => t.ArrivalNotifiedAt, nowPkt)
                    .SetProperty(t => t.GroupArrivalStatus, GroupArrival.AllArrived)
                    .SetProperty(t => t.UpdatedAt, AppClock.Now), ct);

            if (claimed == 1)
            {
                var destination = string.IsNullOrWhiteSpace(task.DestinationName)
                    ? "the destination"
                    : task.DestinationName!.Trim();
                var arrivedMemberNames = await db.TaskRequiredMembers
                    .Where(m => m.TaskId == taskId && m.HasArrived)
                    .Select(m => (m.User.FirstName + " " + m.User.LastName).Trim())
                    .ToListAsync(ct);
                var arrivedMembers = string.Join(", ", arrivedMemberNames);

                db.Notifications.Add(new Notification
                {
                    TaskId = taskId,
                    UserId = task.CreatedBy,
                    SenderId = null,
                    Type = GroupArrival.NotificationType,
                    Message =
                        $"{arrivedMembers} have arrived at {destination}. " +
                        "All required members are here — you can now mark the task Done.",
                    IsRead = false,
                    SentAt = AppClock.Now
                });

                await db.SaveChangesAsync(ct);

                notificationSent = true;

                logger.LogInformation(
                    "Group arrival complete for task {TaskId} ({Count} members). " +
                    "Notified creator {CreatorId}.",
                    taskId, requiredCount, task.CreatedBy);
            }
            await notificationTransaction.CommitAsync(ct);
        }

        // ------------------------------------------------
        // SECOND, INDEPENDENT NOTIFICATION — destination stage
        // ------------------------------------------------
        // Mirrors the block above exactly, against DestinationArrivalNotified
        // rather than ArrivalNotified. Never reuses the first latch, and
        // fires regardless of whether the first notification already did —
        // the two milestones are unrelated once both are configured.
        bool hasDestinationStage = task.DestinationLatitude.HasValue && task.DestinationLongitude.HasValue;

        int destinationArrivedCount = await db.TaskRequiredMembers
            .CountAsync(m => m.TaskId == taskId && m.HasReachedDestination, ct);

        bool allReachedDestination = hasDestinationStage && requiredCount > 0 &&
                                      destinationArrivedCount == requiredCount;

        bool destinationAlertAlreadySent = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => t.DestinationArrivalNotified)
            .SingleAsync(ct);

        bool destinationNotificationSent = false;

        if (allReachedDestination && !destinationAlertAlreadySent)
        {
            await using var destinationNotificationTransaction = await db.Database.BeginTransactionAsync(ct);
            int destinationClaimed = await db.Tasks
                .Where(t => t.Id == taskId && !t.DestinationArrivalNotified)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.DestinationArrivalNotified, true)
                    .SetProperty(t => t.DestinationArrivalNotifiedAt, nowPkt)
                    .SetProperty(t => t.UpdatedAt, AppClock.Now), ct);

            if (destinationClaimed == 1)
            {
                var destination = string.IsNullOrWhiteSpace(task.DestinationName)
                    ? "the destination"
                    : task.DestinationName!.Trim();
                var reachedMemberNames = await db.TaskRequiredMembers
                    .Where(m => m.TaskId == taskId && m.HasReachedDestination)
                    .Select(m => (m.User.FirstName + " " + m.User.LastName).Trim())
                    .ToListAsync(ct);
                var reachedMembers = string.Join(", ", reachedMemberNames);

                db.Notifications.Add(new Notification
                {
                    TaskId = taskId,
                    UserId = task.CreatedBy,
                    SenderId = null,
                    Type = GroupArrival.DestinationNotificationType,
                    Message =
                        $"{reachedMembers} have reached the exact destination at {destination}. " +
                        "All required members are there.",
                    IsRead = false,
                    SentAt = AppClock.Now
                });

                await db.SaveChangesAsync(ct);

                destinationNotificationSent = true;

                logger.LogInformation(
                    "Group destination arrival complete for task {TaskId} ({Count} members). " +
                    "Notified creator {CreatorId}.",
                    taskId, requiredCount, task.CreatedBy);
            }
            await destinationNotificationTransaction.CommitAsync(ct);
        }

        string status = allArrived ? GroupArrival.AllArrived : GroupArrival.Waiting;

        return new ArrivalUpdateResult(
            MemberArrived: inside && member.HasArrived,
            DistanceMeters: Math.Round(distance, 1),
            ArrivedCount: arrivedCount,
            RequiredCount: requiredCount,
            AllArrived: allArrived,
            NotificationSent: notificationSent,
            GroupArrivalStatus: status,
            HasBuildingStage: task.BuildingLatitude.HasValue && task.BuildingLongitude.HasValue,
            HasReachedBuilding: member.HasReachedBuilding,
            DistanceToBuildingMeters: stageEvaluation.DistanceToBuildingMeters.HasValue
                ? Math.Round(stageEvaluation.DistanceToBuildingMeters.Value, 1) : null,
            HasDestinationStage: hasDestinationStage,
            HasReachedDestination: member.HasReachedDestination,
            DistanceToDestinationMeters: stageEvaluation.DistanceToDestinationMeters.HasValue
                ? Math.Round(stageEvaluation.DistanceToDestinationMeters.Value, 1) : null,
            DestinationArrivedCount: destinationArrivedCount,
            AllReachedDestination: allReachedDestination,
            DestinationNotificationSent: destinationNotificationSent,
            FloorKnown: stageEvaluation.FloorKnown,
            FloorEstimate: stageEvaluation.FloorEstimate);
    }

    // ------------------------------------------------------------
    // RESET
    // ------------------------------------------------------------
    /// <summary>
    /// Clears every arrival status and re-arms the notification so the
    /// group can go through the motions again. Creator/group-member only.
    /// Returns false when the task is not a group-arrival task.
    /// </summary>
    public async Task<bool> ResetArrivalAsync(int taskId, CancellationToken ct = default)
    {
        var task = await db.Tasks
            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

        if (task == null)
        {
            return false;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        await db.TaskRequiredMembers
            .Where(m => m.TaskId == taskId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.HasArrived, false)
                .SetProperty(m => m.LeftLocation, false)
                .SetProperty(m => m.ArrivedAt, (DateTime?)null)
                .SetProperty(m => m.LastLatitude, (decimal?)null)
                .SetProperty(m => m.LastLongitude, (decimal?)null)
                .SetProperty(m => m.LastAccuracyMeters, (decimal?)null)
                .SetProperty(m => m.LastLocationAt, (DateTime?)null)
                .SetProperty(m => m.LastDistanceMeters, (double?)null)
                .SetProperty(m => m.HasReachedBuilding, false)
                .SetProperty(m => m.BuildingReachedAt, (DateTime?)null)
                .SetProperty(m => m.HasReachedDestination, false)
                .SetProperty(m => m.DestinationArrivedAt, (DateTime?)null)
                .SetProperty(m => m.DestinationConsecutiveInsideCount, 0)
                .SetProperty(m => m.LastAltitudeMeters, (double?)null)
                .SetProperty(m => m.LastAltitudeAccuracyMeters, (double?)null), ct);

        task.ArrivalNotified = false;
        task.ArrivalNotifiedAt = null;
        task.DestinationArrivalNotified = false;
        task.DestinationArrivalNotifiedAt = null;
        task.BuildingAltitudeMeters = null;
        task.GroupArrivalStatus = GroupArrival.Waiting;
        task.UpdatedAt = AppClock.Now;

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        logger.LogInformation("Arrival tracking reset for task {TaskId}.", taskId);

        return true;
    }

    // ------------------------------------------------------------
    // STATUS SNAPSHOT
    // ------------------------------------------------------------
    /// <summary>
    /// Everything the arrival screen needs, in one query.
    ///
    /// PRIVACY: raw coordinates are returned ONLY to the task creator.
    /// Other group members get each person's arrived flag, timestamp and
    /// distance — enough to see the group's progress — but not a map of
    /// where their colleagues are standing. This is the "do not expose
    /// precise member locations to unauthorized group members" rule.
    /// </summary>
    public async Task<object?> GetStatusAsync(int taskId, int viewerId, CancellationToken ct = default)
    {
        var task = await db.Tasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

        if (task == null)
        {
            return null;
        }

        bool isCreator = task.CreatedBy == viewerId;

        var rows = await db.TaskRequiredMembers
            .AsNoTracking()
            .Where(m => m.TaskId == taskId)
            .OrderBy(m => m.HasArrived)          // arrived first
            .ThenBy(m => m.UserId)
            .Select(m => new
            {
                m.Id,
                m.UserId,
                Name = m.User.FirstName + " " + m.User.LastName,
                m.HasArrived,
                m.LeftLocation,
                m.ArrivedAt,
                m.LastDistanceMeters,
                m.LastAccuracyMeters,
                m.LastLocationAt,
                m.LastLatitude,
                m.LastLongitude,
                m.HasReachedBuilding,
                m.BuildingReachedAt,
                m.HasReachedDestination,
                m.DestinationArrivedAt,
                m.LastAltitudeMeters,
                m.LastAltitudeAccuracyMeters
            })
            .ToListAsync(ct);

        var members = rows.Select(m =>
        {
            bool floorKnown = m.LastAltitudeMeters.HasValue && m.LastAltitudeAccuracyMeters.HasValue &&
                               m.LastAltitudeAccuracyMeters.Value <= GroupArrival.MaxTrustedAltitudeAccuracyMeters &&
                               task.BuildingAltitudeMeters.HasValue;
            int? floorEstimate = floorKnown
                ? (int?)Math.Round((m.LastAltitudeMeters!.Value - (double)task.BuildingAltitudeMeters!.Value) / GroupArrival.MetersPerFloor)
                : null;

            return new
            {
                id = m.Id,
                userId = m.UserId,
                name = (m.Name ?? "").Trim(),
                hasArrived = m.HasArrived,
                arrivalStatus = m.HasArrived ? "ARRIVED" : m.LeftLocation ? "LEFT LOCATION" : m.LastLocationAt == null ? "WAITING" : "ON THE WAY",
                arrivedAt = m.ArrivedAt,
                distanceMeters = m.LastDistanceMeters,
                lastSeenAt = m.LastLocationAt,
                // Coordinates are omitted entirely for non-creators rather than
                // zeroed, so a client cannot mistake 0,0 for a real position.
                lastLatitude = isCreator ? m.LastLatitude : null,
                lastLongitude = isCreator ? m.LastLongitude : null,

                // Stages 2-4. Status flags/timestamps are shown to everyone who
                // can already see this member's row (same tier as hasArrived
                // above); only the raw altitude numbers stay creator-only.
                hasReachedBuilding = m.HasReachedBuilding,
                buildingReachedAt = m.BuildingReachedAt,
                hasReachedDestination = m.HasReachedDestination,
                destinationArrivedAt = m.DestinationArrivedAt,
                floorKnown,
                floorEstimate,
                lastAltitudeMeters = isCreator ? m.LastAltitudeMeters : null,
                lastAltitudeAccuracyMeters = isCreator ? m.LastAltitudeAccuracyMeters : null
            };
        }).ToList();

        int requiredCount = members.Count;
        int arrivedCount = members.Count(m => m.hasArrived);

        object? demoTrip = null;
        bool isViewerRequired = rows.Any(m => m.UserId == viewerId);
        if (isCreator || isViewerRequired)
        {
            var demo = await db.TaskDemoTrips.AsNoTracking()
                .Where(d => d.TaskId == taskId)
                .Select(d => new { d.IsRunning, d.ArrivalNotified, d.DestinationArrivalNotified, d.StartedAt, d.CompletedAt })
                .FirstOrDefaultAsync(ct);
            if (demo != null)
            {
                // Return one row per required member, including members who
                // have not started their own demo yet. Demo coordinates are
                // synthetic and may be shown to the task's required members;
                // real GPS coordinates above remain creator-only.
                var demoRows = await db.TaskRequiredMembers.AsNoTracking()
                    .Where(required => required.TaskId == taskId)
                    .OrderBy(required => required.UserId)
                    .Select(required => new
                    {
                        userId = required.UserId,
                        name = (required.User.FirstName + " " + required.User.LastName).Trim(),
                        simulated = db.TaskDemoTripMembers.AsNoTracking()
                            .Where(simulated => simulated.TaskId == taskId && simulated.UserId == required.UserId)
                            .Select(simulated => new
                            {
                                simulated.Latitude,
                                simulated.Longitude,
                                simulated.DistanceMeters,
                                simulated.HasArrived,
                                simulated.IsRunning,
                                simulated.ArrivedAt,
                                simulated.UpdatedAt,
                                simulated.HasReachedBuilding,
                                simulated.BuildingReachedAt,
                                simulated.HasReachedDestination,
                                simulated.DestinationArrivedAt
                            })
                            .FirstOrDefault()
                    }).ToListAsync(ct);
                var demoMembers = demoRows.Select(member => new
                {
                    userId = member.userId,
                    name = member.name,
                    latitude = member.simulated == null ? (decimal?)null : member.simulated.Latitude,
                    longitude = member.simulated == null ? (decimal?)null : member.simulated.Longitude,
                    distanceMeters = member.simulated == null ? (double?)null : member.simulated.DistanceMeters,
                    hasArrived = member.simulated?.HasArrived ?? false,
                    isRunning = member.simulated?.IsRunning ?? false,
                    arrivalStatus = member.simulated == null
                        ? "WAITING"
                        : member.simulated.HasArrived ? "ARRIVED" : "ON THE WAY",
                    arrivedAt = member.simulated?.ArrivedAt,
                    lastSeenAt = member.simulated?.UpdatedAt,
                    hasReachedBuilding = member.simulated?.HasReachedBuilding ?? false,
                    buildingReachedAt = member.simulated?.BuildingReachedAt,
                    hasReachedDestination = member.simulated?.HasReachedDestination ?? false,
                    destinationArrivedAt = member.simulated?.DestinationArrivedAt
                }).ToList();
                demoTrip = new
                {
                    isRunning = demo.IsRunning,
                    allArrived = demoMembers.Count > 0 && demoMembers.All(m => m.hasArrived),
                    arrivalNotified = demo.ArrivalNotified,
                    allReachedDestination = task.DestinationLatitude.HasValue && task.DestinationLongitude.HasValue &&
                                             demoMembers.Count > 0 && demoMembers.All(m => m.hasReachedDestination),
                    destinationArrivalNotified = demo.DestinationArrivalNotified,
                    startedAt = demo.StartedAt,
                    completedAt = demo.CompletedAt,
                    members = demoMembers
                };
            }
        }

        return new
        {
            taskId = task.Id,
            title = task.Title,
            description = task.Description,

            isTimeBased = task.IsTimeBased,
            dueDate = task.DueDate,
            dueTime = task.DueTime,

            groupId = task.GroupId,

            destinationName = task.DestinationName,
            destinationAddress = task.DestinationAddress,
            latitude = task.Latitude,
            longitude = task.Longitude,
            geofenceRadiusMeters = task.GeofenceRadiusMeters,

            status = task.Status,
            groupArrivalStatus = task.GroupArrivalStatus ?? GroupArrival.Waiting,
            arrivalNotified = task.ArrivalNotified,
            arrivalNotifiedAt = task.ArrivalNotifiedAt,

            requiredCount,
            arrivedCount,
            remainingCount = requiredCount - arrivedCount,

            // The single fact the UI keys its banner off. Computed here, never
            // taken from the client.
            isComplete = requiredCount > 0 && arrivedCount == requiredCount,

            // -------- Stages 2-4 — building / floor / destination --------
            // hasBuildingStage/hasDestinationStage are false (and every
            // other field below meaningless-but-harmless) for every arrival
            // task created before this feature, since the coordinates are
            // null — the UI is expected to gate its new sections on these.
            hasBuildingStage = task.BuildingLatitude.HasValue && task.BuildingLongitude.HasValue,
            buildingLatitude = task.BuildingLatitude,
            buildingLongitude = task.BuildingLongitude,
            buildingGeofenceRadiusMeters = task.BuildingGeofenceRadiusMeters,
            floorLabel = task.FloorLabel,

            hasDestinationStage = task.DestinationLatitude.HasValue && task.DestinationLongitude.HasValue,
            destinationLatitude = task.DestinationLatitude,
            destinationLongitude = task.DestinationLongitude,
            destinationGeofenceRadiusMeters = task.DestinationGeofenceRadiusMeters,
            destinationArrivedCount = members.Count(m => m.hasReachedDestination),
            destinationArrivalNotified = task.DestinationArrivalNotified,
            destinationArrivalNotifiedAt = task.DestinationArrivalNotifiedAt,
            isDestinationComplete = task.DestinationLatitude.HasValue && task.DestinationLongitude.HasValue &&
                                     requiredCount > 0 && members.Count(m => m.hasReachedDestination) == requiredCount,

            canReset = isCreator,
            canResetDemo = isCreator,
            canSeeLocations = isCreator,
            isTaskCreator = isCreator,
            demoTrip,

            // The client needs to know whether THIS viewer must stream their
            // position. Reported by the server so the app never has to guess
            // (and never starts a watcher for a bystander).
            viewerUserId = viewerId,
            isViewerRequired,

            members
        };
    }

    // ------------------------------------------------------------
    // HELPERS
    // ------------------------------------------------------------
    /// <summary>
    /// Is this task still worth tracking? Done/Cancelled/Ignored tasks are
    /// not, and neither is an explicitly cancelled arrival session.
    /// </summary>
    public static bool IsTrackingActive(Models.Task task)
    {
        if (string.Equals(task.GroupArrivalStatus, GroupArrival.Cancelled,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(task.Status, "Done", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(task.Status, "Completed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(task.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(task.Status, "Ignored", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(task.Status, "Expired", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A time-based task stops tracking once it is a long way past due
        // (24 h grace) so a forgotten task cannot collect locations forever.
        if (task.IsTimeBased && task.DueDate.HasValue && task.DueTime.HasValue)
        {
            var due = task.DueDate.Value.ToDateTime(task.DueTime.Value);

            if (AppClock.Now > due.AddHours(24))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Distance in metres between the last fix and the destination.</summary>
    public static double DistanceToTask(double lat, double lon, Models.Task task)
    {
        if (task.Latitude == null || task.Longitude == null)
        {
            return double.MaxValue;
        }

        return HaversineMeters(
            lat, lon,
            (double)task.Latitude.Value, (double)task.Longitude.Value);
    }
}



































//using Microsoft.EntityFrameworkCore;
//using TODOLISTAPI.Models;
//using Task = System.Threading.Tasks.Task;

//namespace TODOLISTAPI.Services;

//// ============================================================
//// GROUP ARRIVAL SERVICE
//// ------------------------------------------------------------
//// The single place that decides whether a member has arrived and
//// whether the group is complete.
////
//// WHY THIS IS SERVER-SIDE
//// The client sends its GPS fix and nothing else. It cannot send
//// "I have arrived", and it certainly cannot send "everyone has
//// arrived". Everything below is computed from coordinates the
//// server received, against a destination the server stored, using
//// a radius the server validated. A modified app cannot fake the
//// AllArrived state; the worst it can do is lie about its own
//// position, which is outside the threat model of any geofencing
//// feature.
////
//// CONCURRENCY
//// Two members can cross the fence within the same millisecond.
//// Both requests would then read "all arrived = true" and both
//// would try to notify. The guard is a CONDITIONAL UPDATE
//// (ExecuteUpdateAsync ... WHERE ArrivalNotified = 0) whose
//// affected-row count is checked. SQL Server serialises those
//// updates on the row, so exactly one request sees 1 row affected
//// and owns the notification. The other sees 0 and stays silent.
//// ============================================================

//public static class GroupArrival
//{
//    /// <summary>Status values stored in Tasks.GroupArrivalStatus.</summary>
//    public const string Waiting = "WaitingForMembers";
//    public const string AllArrived = "AllArrived";
//    public const string Cancelled = "Cancelled";

//    /// <summary>Notification.Type written for the final alert.</summary>
//    public const string NotificationType = "GroupArrived";

//    public const int DefaultRadiusMeters = 200;

//    public const int MinRadiusMeters = 10;
//    public const int MaxRadiusMeters = 100_000;
//}

///// <summary>
///// Result of a location update, so the endpoint can return the same
///// shape the arrival screen already shows without a second query.
///// </summary>
//public sealed record ArrivalUpdateResult(
//    bool MemberArrived,
//    double DistanceMeters,
//    int ArrivedCount,
//    int RequiredCount,
//    bool AllArrived,
//    bool NotificationSent,
//    string GroupArrivalStatus);

//public sealed class GroupArrivalService(TodoSmartAlertsContext db, ILogger<GroupArrivalService> logger)
//{
//    // ------------------------------------------------------------
//    // HAVERSINE
//    // ------------------------------------------------------------
//    // Great-circle distance on a spherical Earth. Sufficient accuracy
//    // for a 200 m fence: the spherical model is off by under 0.5%
//    // anywhere on land, i.e. ~1 m at this scale, which is well inside
//    // consumer GPS error (5–20 m). Vincenty's formulae would be more
//    // precise and entirely pointless here.
//    //
//    // 6371000 is the MEAN Earth radius in metres. Using 6378 km
//    // (equatorial) would inflate distances by ~0.3%.
//    // ------------------------------------------------------------
//    private const double EarthRadiusMeters = 6_371_000d;

//    public static double HaversineMeters(
//        double lat1, double lon1, double lat2, double lon2)
//    {
//        const double toRad = Math.PI / 180d;

//        double dLat = (lat2 - lat1) * toRad;
//        double dLon = (lon2 - lon1) * toRad;

//        double a =
//            Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
//            Math.Cos(lat1 * toRad) * Math.Cos(lat2 * toRad) *
//            Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

//        double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));

//        return EarthRadiusMeters * c;
//    }

//    // ------------------------------------------------------------
//    // LOAD + AUTHORISE
//    // ------------------------------------------------------------
//    /// <summary>
//    /// Loads a task that has group-arrival enabled. Returns null when the
//    /// task is not a group-arrival task, so the caller can 400/404 without
//    /// leaking whether the id exists.
//    /// </summary>
//    public Task<Models.Task?> FindArrivalTaskAsync(int taskId, CancellationToken ct = default) =>
//        db.Tasks
//            .AsNoTracking()
//            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

//    /// <summary>Is this user on the required list for the task?</summary>
//    public Task<bool> IsRequiredMemberAsync(int taskId, int userId, CancellationToken ct = default) =>
//        db.TaskRequiredMembers
//            .AsNoTracking()
//            .AnyAsync(m => m.TaskId == taskId && m.UserId == userId, ct);

//    /// <summary>
//    /// The creator, or a live member of the task's group, may reset arrival
//    /// tracking. Mirrors the permission model used by the rest of the API.
//    /// </summary>
//    public async Task<bool> CanManageTaskAsync(int taskId, int userId, CancellationToken ct = default)
//    {
//        var task = await db.Tasks
//            .AsNoTracking()
//            .Where(t => t.Id == taskId)
//            .Select(t => new { t.CreatedBy, t.GroupId })
//            .FirstOrDefaultAsync(ct);

//        if (task == null)
//        {
//            return false;
//        }

//        if (task.CreatedBy == userId)
//        {
//            return true;
//        }

//        if (task.GroupId == null)
//        {
//            return false;
//        }

//        var nowPkt = AppClock.Now;

//        return await db.GroupMembers
//            .Where(m => m.GroupId == task.GroupId.Value && m.UserId == userId)
//            .WhereLive(nowPkt)
//            .AnyAsync(ct);
//    }

//    // ------------------------------------------------------------
//    // RECORD A LOCATION
//    // ------------------------------------------------------------
//    /// <summary>
//    /// Applies one GPS fix from a required member and reports the new
//    /// group state. This is the ONLY method that can move a task to
//    /// AllArrived.
//    ///
//    /// Returns null when the task is not active (cancelled / completed),
//    /// so the client can stop its watcher instead of polling forever.
//    /// </summary>
//    public async Task<ArrivalUpdateResult?> RecordLocationAsync(
//        int taskId,
//        int userId,
//        double latitude,
//        double longitude,
//        double? accuracyMeters,
//        CancellationToken ct = default)
//    {
//        var task = await db.Tasks
//            .FirstOrDefaultAsync(t => t.Id == taskId, ct);

//        if (task == null || !task.IsGroupArrival)
//        {
//            return null;
//        }

//        // A task that is done, cancelled or ignored is no longer tracked.
//        // This is where "stop tracking when completed/cancelled" is
//        // enforced server-side, whatever the app does.
//        if (!IsTrackingActive(task))
//        {
//            return null;
//        }

//        if (task.Latitude == null || task.Longitude == null)
//        {
//            return null;
//        }

//        var member = await db.TaskRequiredMembers
//            .FirstOrDefaultAsync(m => m.TaskId == taskId && m.UserId == userId, ct);

//        // Not a required member -> the endpoint turns this into a 403.
//        if (member == null)
//        {
//            return null;
//        }

//        double distance = HaversineMeters(
//            (double)latitude, (double)longitude,
//            (double)task.Latitude.Value, (double)task.Longitude.Value);

//        // Require the reported accuracy circle to be fully inside before
//        // recording arrival. A margin below prevents jitter at departure.
//        var accuracy = Math.Max(0, accuracyMeters ?? 0);
//        bool inside = distance + accuracy <= task.GeofenceRadiusMeters;

//        var nowPkt = AppClock.Now;

//        member.LastLatitude = (decimal)latitude;
//        member.LastLongitude = (decimal)longitude;
//        member.LastAccuracyMeters = accuracyMeters.HasValue ? (decimal)accuracyMeters.Value : null;
//        member.LastLocationAt = nowPkt;
//        member.LastDistanceMeters = distance;

//        // Keep the live arrival state current until the task is marked Done.
//        // The notification latch below remains set after the first alert, so
//        // departures and later re-arrivals update progress without sending
//        // repeated alerts for the same cycle.
//        if (!string.Equals(task.Status, "Done", StringComparison.OrdinalIgnoreCase))
//        {
//            if (inside && !member.HasArrived)
//            {
//                member.HasArrived = true;
//                member.LeftLocation = false;
//                member.ArrivedAt = nowPkt;
//            }
//            else if (distance - accuracy > task.GeofenceRadiusMeters + 20 && member.HasArrived)
//            {
//                // Left before the alert: required by scenario 7.
//                member.HasArrived = false;
//                member.LeftLocation = true;
//                member.ArrivedAt = null;
//            }
//        }

//        await db.SaveChangesAsync(ct);

//        int requiredCount = await db.TaskRequiredMembers
//            .CountAsync(m => m.TaskId == taskId, ct);

//        int arrivedCount = await db.TaskRequiredMembers
//            .CountAsync(m => m.TaskId == taskId && m.HasArrived, ct);

//        bool allArrived = requiredCount > 0 && arrivedCount == requiredCount;
//        bool alertAlreadySent = await db.Tasks.AsNoTracking()
//            .Where(t => t.Id == taskId)
//            .Select(t => t.ArrivalNotified)
//            .SingleAsync(ct);

//        if (alertAlreadySent)
//        {
//            var currentStatus = allArrived ? GroupArrival.AllArrived : GroupArrival.Waiting;
//            if (!string.Equals(task.GroupArrivalStatus, currentStatus, StringComparison.OrdinalIgnoreCase))
//            {
//                task.GroupArrivalStatus = currentStatus;
//                task.UpdatedAt = AppClock.Now;
//                await db.SaveChangesAsync(ct);
//            }
//        }

//        bool notificationSent = false;

//        // ------------------------------------------------
//        // THE ONLY PLACE A GROUP CAN BE MARKED COMPLETE
//        // ------------------------------------------------
//        // Guarded by a conditional UPDATE. If a second member arrived at
//        // the same instant, its UPDATE matches 0 rows and it stays quiet.
//        if (allArrived && !alertAlreadySent)
//        {
//            await using var notificationTransaction = await db.Database.BeginTransactionAsync(ct);
//            int claimed = await db.Tasks
//                .Where(t => t.Id == taskId && !t.ArrivalNotified)
//                .ExecuteUpdateAsync(s => s
//                    .SetProperty(t => t.ArrivalNotified, true)
//                    .SetProperty(t => t.ArrivalNotifiedAt, nowPkt)
//                    .SetProperty(t => t.GroupArrivalStatus, GroupArrival.AllArrived)
//                    .SetProperty(t => t.UpdatedAt, AppClock.Now), ct);

//            if (claimed == 1)
//            {
//                var destination = string.IsNullOrWhiteSpace(task.DestinationName)
//                    ? "the destination"
//                    : task.DestinationName!.Trim();
//                var arrivedMemberNames = await db.TaskRequiredMembers
//                    .Where(m => m.TaskId == taskId && m.HasArrived)
//                    .Select(m => (m.User.FirstName + " " + m.User.LastName).Trim())
//                    .ToListAsync(ct);
//                var arrivedMembers = string.Join(", ", arrivedMemberNames);

//                db.Notifications.Add(new Notification
//                {
//                    TaskId = taskId,
//                    UserId = task.CreatedBy,
//                    SenderId = null,
//                    Type = GroupArrival.NotificationType,
//                    Message =
//                        $"{arrivedMembers} have arrived at {destination}. " +
//                        "All required members are here — you can now mark the task Done.",
//                    IsRead = false,
//                    SentAt = AppClock.Now
//                });

//                await db.SaveChangesAsync(ct);

//                notificationSent = true;

//                logger.LogInformation(
//                    "Group arrival complete for task {TaskId} ({Count} members). " +
//                    "Notified creator {CreatorId}.",
//                    taskId, requiredCount, task.CreatedBy);
//            }
//            await notificationTransaction.CommitAsync(ct);
//        }

//        string status = allArrived ? GroupArrival.AllArrived : GroupArrival.Waiting;

//        return new ArrivalUpdateResult(
//            MemberArrived: inside && member.HasArrived,
//            DistanceMeters: Math.Round(distance, 1),
//            ArrivedCount: arrivedCount,
//            RequiredCount: requiredCount,
//            AllArrived: allArrived,
//            NotificationSent: notificationSent,
//            GroupArrivalStatus: status);
//    }

//    // ------------------------------------------------------------
//    // RESET
//    // ------------------------------------------------------------
//    /// <summary>
//    /// Clears every arrival status and re-arms the notification so the
//    /// group can go through the motions again. Creator/group-member only.
//    /// Returns false when the task is not a group-arrival task.
//    /// </summary>
//    public async Task<bool> ResetArrivalAsync(int taskId, CancellationToken ct = default)
//    {
//        var task = await db.Tasks
//            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

//        if (task == null)
//        {
//            return false;
//        }

//        await using var transaction = await db.Database.BeginTransactionAsync(ct);

//        await db.TaskRequiredMembers
//            .Where(m => m.TaskId == taskId)
//            .ExecuteUpdateAsync(s => s
//                .SetProperty(m => m.HasArrived, false)
//                .SetProperty(m => m.LeftLocation, false)
//                .SetProperty(m => m.ArrivedAt, (DateTime?)null)
//                .SetProperty(m => m.LastLatitude, (decimal?)null)
//                .SetProperty(m => m.LastLongitude, (decimal?)null)
//                .SetProperty(m => m.LastAccuracyMeters, (decimal?)null)
//                .SetProperty(m => m.LastLocationAt, (DateTime?)null)
//                .SetProperty(m => m.LastDistanceMeters, (double?)null), ct);

//        task.ArrivalNotified = false;
//        task.ArrivalNotifiedAt = null;
//        task.GroupArrivalStatus = GroupArrival.Waiting;
//        task.UpdatedAt = AppClock.Now;

//        await db.SaveChangesAsync(ct);
//        await transaction.CommitAsync(ct);

//        logger.LogInformation("Arrival tracking reset for task {TaskId}.", taskId);

//        return true;
//    }

//    // ------------------------------------------------------------
//    // STATUS SNAPSHOT
//    // ------------------------------------------------------------
//    /// <summary>
//    /// Everything the arrival screen needs, in one query.
//    ///
//    /// PRIVACY: raw coordinates are returned ONLY to the task creator.
//    /// Other group members get each person's arrived flag, timestamp and
//    /// distance — enough to see the group's progress — but not a map of
//    /// where their colleagues are standing. This is the "do not expose
//    /// precise member locations to unauthorized group members" rule.
//    /// </summary>
//    public async Task<object?> GetStatusAsync(int taskId, int viewerId, CancellationToken ct = default)
//    {
//        var task = await db.Tasks
//            .AsNoTracking()
//            .FirstOrDefaultAsync(t => t.Id == taskId && t.IsGroupArrival, ct);

//        if (task == null)
//        {
//            return null;
//        }

//        bool isCreator = task.CreatedBy == viewerId;

//        var rows = await db.TaskRequiredMembers
//            .AsNoTracking()
//            .Where(m => m.TaskId == taskId)
//            .OrderBy(m => m.HasArrived)          // arrived first
//            .ThenBy(m => m.UserId)
//            .Select(m => new
//            {
//                m.Id,
//                m.UserId,
//                Name = m.User.FirstName + " " + m.User.LastName,
//                m.HasArrived,
//                m.LeftLocation,
//                m.ArrivedAt,
//                m.LastDistanceMeters,
//                m.LastAccuracyMeters,
//                m.LastLocationAt,
//                m.LastLatitude,
//                m.LastLongitude
//            })
//            .ToListAsync(ct);

//        var members = rows.Select(m => new
//        {
//            id = m.Id,
//            userId = m.UserId,
//            name = (m.Name ?? "").Trim(),
//            hasArrived = m.HasArrived,
//            arrivalStatus = m.HasArrived ? "ARRIVED" : m.LeftLocation ? "LEFT LOCATION" : m.LastLocationAt == null ? "WAITING" : "ON THE WAY",
//            arrivedAt = m.ArrivedAt,
//            distanceMeters = m.LastDistanceMeters,
//            lastSeenAt = m.LastLocationAt,
//            // Coordinates are omitted entirely for non-creators rather than
//            // zeroed, so a client cannot mistake 0,0 for a real position.
//            lastLatitude = isCreator ? m.LastLatitude : null,
//            lastLongitude = isCreator ? m.LastLongitude : null
//        }).ToList();

//        int requiredCount = members.Count;
//        int arrivedCount = members.Count(m => m.hasArrived);

//        object? demoTrip = null;
//        bool isViewerRequired = rows.Any(m => m.UserId == viewerId);
//        if (isCreator || isViewerRequired)
//        {
//            var demo = await db.TaskDemoTrips.AsNoTracking()
//                .Where(d => d.TaskId == taskId)
//                .Select(d => new { d.IsRunning, d.ArrivalNotified, d.StartedAt, d.CompletedAt })
//                .FirstOrDefaultAsync(ct);
//            if (demo != null)
//            {
//                // Return one row per required member, including members who
//                // have not started their own demo yet. Demo coordinates are
//                // synthetic and may be shown to the task's required members;
//                // real GPS coordinates above remain creator-only.
//                var demoRows = await db.TaskRequiredMembers.AsNoTracking()
//                    .Where(required => required.TaskId == taskId)
//                    .OrderBy(required => required.UserId)
//                    .Select(required => new
//                    {
//                        userId = required.UserId,
//                        name = (required.User.FirstName + " " + required.User.LastName).Trim(),
//                        simulated = db.TaskDemoTripMembers.AsNoTracking()
//                            .Where(simulated => simulated.TaskId == taskId && simulated.UserId == required.UserId)
//                            .Select(simulated => new
//                            {
//                                simulated.Latitude,
//                                simulated.Longitude,
//                                simulated.DistanceMeters,
//                                simulated.HasArrived,
//                                simulated.IsRunning,
//                                simulated.ArrivedAt,
//                                simulated.UpdatedAt
//                            })
//                            .FirstOrDefault()
//                    }).ToListAsync(ct);
//                var demoMembers = demoRows.Select(member => new
//                {
//                    userId = member.userId,
//                    name = member.name,
//                    latitude = member.simulated == null ? (decimal?)null : member.simulated.Latitude,
//                    longitude = member.simulated == null ? (decimal?)null : member.simulated.Longitude,
//                    distanceMeters = member.simulated == null ? (double?)null : member.simulated.DistanceMeters,
//                    hasArrived = member.simulated?.HasArrived ?? false,
//                    isRunning = member.simulated?.IsRunning ?? false,
//                    arrivalStatus = member.simulated == null
//                        ? "WAITING"
//                        : member.simulated.HasArrived ? "ARRIVED" : "ON THE WAY",
//                    arrivedAt = member.simulated?.ArrivedAt,
//                    lastSeenAt = member.simulated?.UpdatedAt
//                }).ToList();
//                demoTrip = new
//                {
//                    isRunning = demo.IsRunning,
//                    allArrived = demoMembers.Count > 0 && demoMembers.All(m => m.hasArrived),
//                    arrivalNotified = demo.ArrivalNotified,
//                    startedAt = demo.StartedAt,
//                    completedAt = demo.CompletedAt,
//                    members = demoMembers
//                };
//            }
//        }

//        return new
//        {
//            taskId = task.Id,
//            title = task.Title,
//            description = task.Description,

//            isTimeBased = task.IsTimeBased,
//            dueDate = task.DueDate,
//            dueTime = task.DueTime,

//            groupId = task.GroupId,

//            destinationName = task.DestinationName,
//            destinationAddress = task.DestinationAddress,
//            latitude = task.Latitude,
//            longitude = task.Longitude,
//            geofenceRadiusMeters = task.GeofenceRadiusMeters,

//            status = task.Status,
//            groupArrivalStatus = task.GroupArrivalStatus ?? GroupArrival.Waiting,
//            arrivalNotified = task.ArrivalNotified,
//            arrivalNotifiedAt = task.ArrivalNotifiedAt,

//            requiredCount,
//            arrivedCount,
//            remainingCount = requiredCount - arrivedCount,

//            // The single fact the UI keys its banner off. Computed here, never
//            // taken from the client.
//            isComplete = requiredCount > 0 && arrivedCount == requiredCount,

//            canReset = isCreator,
//            canResetDemo = isCreator,
//            canSeeLocations = isCreator,
//            isTaskCreator = isCreator,
//            demoTrip,

//            // The client needs to know whether THIS viewer must stream their
//            // position. Reported by the server so the app never has to guess
//            // (and never starts a watcher for a bystander).
//            viewerUserId = viewerId,
//            isViewerRequired,

//            members
//        };
//    }

//    // ------------------------------------------------------------
//    // HELPERS
//    // ------------------------------------------------------------
//    /// <summary>
//    /// Is this task still worth tracking? Done/Cancelled/Ignored tasks are
//    /// not, and neither is an explicitly cancelled arrival session.
//    /// </summary>
//    public static bool IsTrackingActive(Models.Task task)
//    {
//        if (string.Equals(task.GroupArrivalStatus, GroupArrival.Cancelled,
//                StringComparison.OrdinalIgnoreCase))
//        {
//            return false;
//        }

//        if (string.Equals(task.Status, "Done", StringComparison.OrdinalIgnoreCase) ||
//            string.Equals(task.Status, "Completed", StringComparison.OrdinalIgnoreCase) ||
//            string.Equals(task.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
//            string.Equals(task.Status, "Ignored", StringComparison.OrdinalIgnoreCase))
//        {
//            return false;
//        }

//        // A time-based task stops tracking once it is a long way past due
//        // (24 h grace) so a forgotten task cannot collect locations forever.
//        if (task.IsTimeBased && task.DueDate.HasValue && task.DueTime.HasValue)
//        {
//            var due = task.DueDate.Value.ToDateTime(task.DueTime.Value);

//            if (AppClock.Now > due.AddHours(24))
//            {
//                return false;
//            }
//        }

//        return true;
//    }

//    /// <summary>Distance in metres between the last fix and the destination.</summary>
//    public static double DistanceToTask(double lat, double lon, Models.Task task)
//    {
//        if (task.Latitude == null || task.Longitude == null)
//        {
//            return double.MaxValue;
//        }

//        return HaversineMeters(
//            lat, lon,
//            (double)task.Latitude.Value, (double)task.Longitude.Value);
//    }
//}
