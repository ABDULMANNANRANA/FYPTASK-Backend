using System.Dynamic;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

/// <summary>
/// Effective (calculated) dependency state of one task. "Blocked"
/// lives ONLY here — never in Tasks.Status — so completing,
/// reopening or cancelling a prerequisite can never corrupt a
/// dependent task's real status. See DependencyGraph for the
/// recursive effective-completion rule.
/// </summary>
public sealed class TaskDependencyInfo
{
    public int TaskId { get; set; }

    /// <summary>
    /// True while the task is not Done and at least one prerequisite
    /// is not effectively completed. A Done task is never reported
    /// as blocked (its stored state wins); if its prerequisites were
    /// reopened it simply stops being *effectively* completed, which
    /// blocks ITS dependents again.
    /// </summary>
    public bool IsBlocked { get; set; }

    /// <summary>Stored Done AND every prerequisite effectively completed.</summary>
    public bool IsEffectivelyCompleted { get; set; }

    public int DependencyCount { get; set; }

    /// <summary>Prerequisites whose stored Status is Done.</summary>
    public int CompletedDependencyCount { get; set; }

    /// <summary>Prerequisites that are effectively completed (recursive).</summary>
    public int EffectiveCompletedDependencyCount { get; set; }

    /// <summary>Human-readable reason while blocked, otherwise null.</summary>
    public string? BlockedReason { get; set; }

    /// <summary>All prerequisites: { dependencyId, taskId, title, status, isCompleted, isEffectivelyCompleted }.</summary>
    public List<object> Dependencies { get; } = new();

    /// <summary>Prerequisites that are not effectively completed (same shape).</summary>
    public List<object> IncompleteDependencies { get; } = new();

    /// <summary>Titles of IncompleteDependencies, for messages.</summary>
    public List<string> IncompleteTitles { get; } = new();

    /// <summary>Tasks waiting for this one: { taskId, title, status }. Filled only when requested.</summary>
    public List<object> DependentTasks { get; } = new();

    public static TaskDependencyInfo Empty(int taskId) => new() { TaskId = taskId };
}

/// <summary>
/// ============================================================
/// TASK DEPENDENCY SERVICE (Task 4)
/// ============================================================
///
/// Single owner of every dependency rule for BOTH personal and
/// group tasks (one common TaskDependencies table):
///
///  * permissions — mirrors the existing services
///    (TaskRecurrenceService / GroupArrivalService): the task
///    creator can always manage; a live group member can manage
///    group tasks; personal tasks are creator-only (private);
///    viewing follows the same pattern plus the assignee and the
///    group creator. No new roles are introduced.
///  * scope — both tasks personal, or both in the same group.
///    Cross-scope links are rejected here, on the server.
///  * cycle-freedom — DependencyGraph.WouldCreateCycle over the
///    transitive closure, called by the controller INSIDE a
///    Serializable transaction so concurrent updates cannot race
///    a cycle into existence.
///  * blocked calculation — effective completion is recursive
///    (see DependencyGraph.IsEffectivelyCompleted), computed from
///    batched queries: one closure load serves a whole task list,
///    so list endpoints enrich without N+1 queries.
///
/// Blocked-task completion enforcement itself lives in
/// TaskController.MarkDone (the single completion choke point),
/// which asks this service which prerequisites are incomplete.
/// ============================================================
public sealed class TaskDependencyService(TodoSmartAlertsContext context, TaskVisibilityAccess visibility)
{
    private sealed record TaskNode(
        int Id, string Title, string Status, int? GroupId, int CreatedBy, int? AssignedTo);

    private sealed record GraphClosure(
        Dictionary<int, TaskNode> Nodes,
        Dictionary<int, List<int>> Edges,
        Dictionary<(int TaskId, int DependsOnTaskId), int> DependencyIds);

    // --------------------------------------------------------
    // Permissions (mirrors TaskRecurrenceService.CanView/CanManage)
    // --------------------------------------------------------

    public Task<bool> IsLiveGroupMemberAsync(int groupId, int userId, CancellationToken ct = default)
        => context.GroupMembers.AsNoTracking()
            .Where(m => m.GroupId == groupId && m.UserId == userId)
            .WhereLive(AppClock.Now)
            .AnyAsync(ct);

    /// <summary>
    /// Personal: only the owner (creator) may see dependencies —
    /// they stay private even from an assignee. Group: creator,
    /// assignee, any live member, or the group creator. Also widened
    /// (view only, same as task comments) by the task's own
    /// Visibility setting — see TaskVisibilityAccess.
    /// </summary>
    public async Task<bool> CanViewDependenciesAsync(Models.Task task, int userId, CancellationToken ct = default)
    {
        if (task.GroupId == null)
        {
            if (task.CreatedBy == userId)
            {
                return true;
            }
        }
        else
        {
            if (task.CreatedBy == userId || task.AssignedTo == userId)
            {
                return true;
            }

            if (await IsLiveGroupMemberAsync(task.GroupId.Value, userId, ct))
            {
                return true;
            }

            if (await context.GroupsUsers.AsNoTracking()
                .AnyAsync(g => g.Id == task.GroupId.Value && g.CreatedBy == userId, ct))
            {
                return true;
            }
        }

        return await visibility.CanViewTaskAsync(task, userId, ct);
    }

    /// <summary>
    /// Personal: only the owner. Group: the task creator or any
    /// live group member (exactly TaskRecurrenceService.CanManageAsync
    /// / GroupArrivalService.CanManageTaskAsync — no new roles).
    /// </summary>
    public async Task<bool> CanManageDependenciesAsync(Models.Task task, int userId, CancellationToken ct = default)
    {
        if (task.CreatedBy == userId)
        {
            return true;
        }

        if (task.GroupId == null)
        {
            return false;
        }

        return await IsLiveGroupMemberAsync(task.GroupId.Value, userId, ct);
    }

    // --------------------------------------------------------
    // Validation of a proposed prerequisite set
    // --------------------------------------------------------

    /// <summary>
    /// Validates a COMPLETE proposed prerequisite set for a task
    /// (used identically by add and by replace/PUT, and always
    /// called inside the caller's transaction). Returns a user
    /// facing error + HTTP status, or (null, 200) when valid.
    /// </summary>
    public async Task<(string? Error, int StatusCode)> ValidateDependencySetAsync(
        Models.Task dependent, IReadOnlyList<int> prerequisiteIds, int userId,
        CancellationToken cancellationToken = default)
    {
        if (prerequisiteIds.Contains(dependent.Id))
        {
            return ("A task cannot depend on itself.", 400);
        }

        var distinct = prerequisiteIds.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return (null, 200);
        }

        var prerequisites = await context.Tasks.AsNoTracking()
            .Where(t => distinct.Contains(t.Id))
            .ToListAsync(cancellationToken);

        if (prerequisites.Count != distinct.Count)
        {
            return ("One or more prerequisite tasks could not be found.", 400);
        }

        foreach (var prerequisite in prerequisites)
        {
            // int? != int? is true when exactly one side is null
            // (personal vs group) or the groups differ — one check
            // covers cross-personal, cross-group and mixed links.
            if (prerequisite.GroupId != dependent.GroupId)
            {
                return ("Prerequisite tasks must be in the same list as this task: "
                      + "personal tasks can only depend on your personal tasks, and "
                      + "group tasks can only depend on tasks from the same group.", 400);
            }

            if (dependent.GroupId == null && prerequisite.CreatedBy != userId)
            {
                // Deliberately generic: never confirm whose task it is.
                return ("Personal task dependencies can only link your own personal tasks.", 403);
            }

            // Cancelled / Ignored / Expired tasks can never become Done, so a
            // dependency on them would block the dependent task forever.
            if (string.Equals(prerequisite.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prerequisite.Status, "Ignored", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prerequisite.Status, "Expired", StringComparison.OrdinalIgnoreCase))
            {
                return ($"\"{prerequisite.Title}\" is {prerequisite.Status} and cannot be added as a prerequisite.", 400);
            }
        }

        var closure = await LoadClosureAsync(distinct.Append(dependent.Id), cancellationToken);
        var edgesById = closure.Edges.ToDictionary(
            kv => kv.Key, kv => (IReadOnlyCollection<int>)kv.Value);

        if (DependencyGraph.WouldCreateCycle(edgesById, dependent.Id, distinct))
        {
            return ("Cannot create this dependency because it would create a circular dependency.", 400);
        }

        return (null, 200);
    }

    // --------------------------------------------------------
    // Blocked-state calculation (batched, closure-based)
    // --------------------------------------------------------

    /// <summary>
    /// Builds dependency info for a batch of tasks with a small
    /// number of queries total (the transitive closure of their
    /// prerequisites), regardless of list size.
    /// </summary>
    public async Task<Dictionary<int, TaskDependencyInfo>> GetInfosAsync(
        IReadOnlyCollection<int> taskIds, bool includeDependents = false,
        CancellationToken cancellationToken = default)
    {
        var seeds = taskIds.Distinct().ToList();
        var result = new Dictionary<int, TaskDependencyInfo>();
        if (seeds.Count == 0)
        {
            return result;
        }

        var closure = await LoadClosureAsync(seeds, cancellationToken);
        var statusById = closure.Nodes.ToDictionary(
            kv => kv.Key, kv => (string?)kv.Value.Status);
        var edgesById = closure.Edges.ToDictionary(
            kv => kv.Key, kv => (IReadOnlyCollection<int>)kv.Value);
        var memo = new Dictionary<int, bool>();

        bool Effective(int id) => DependencyGraph.IsEffectivelyCompleted(
            id, statusById, edgesById, memo, new HashSet<int>());

        foreach (var seed in seeds)
        {
            var info = new TaskDependencyInfo { TaskId = seed };
            result[seed] = info;

            if (!closure.Nodes.TryGetValue(seed, out var node))
            {
                continue; // deleted/missing task: counts as not completed
            }

            info.IsEffectivelyCompleted = Effective(seed);
            var prerequisiteIds = closure.Edges.TryGetValue(seed, out var list)
                ? list
                : new List<int>();
            info.DependencyCount = prerequisiteIds.Count;

            foreach (var prerequisiteId in prerequisiteIds)
            {
                closure.Nodes.TryGetValue(prerequisiteId, out var prerequisiteNode);
                var title = prerequisiteNode?.Title ?? "(deleted task)";
                var status = prerequisiteNode?.Status ?? "Deleted";
                var storedDone = string.Equals(status, "Done", StringComparison.OrdinalIgnoreCase);
                var effectivelyCompleted = prerequisiteNode != null && Effective(prerequisiteId);

                if (storedDone) info.CompletedDependencyCount++;
                if (effectivelyCompleted) info.EffectiveCompletedDependencyCount++;

                var entry = new
                {
                    dependencyId = closure.DependencyIds.TryGetValue((seed, prerequisiteId), out var depId) ? depId : 0,
                    taskId = prerequisiteId,
                    title,
                    status,
                    isCompleted = storedDone,
                    isEffectivelyCompleted = effectivelyCompleted
                };

                info.Dependencies.Add(entry);
                if (!effectivelyCompleted)
                {
                    info.IncompleteDependencies.Add(entry);
                    info.IncompleteTitles.Add(title);
                }
            }

            info.IsBlocked =
                !string.Equals(node.Status, "Done", StringComparison.OrdinalIgnoreCase)
                && info.IncompleteDependencies.Count > 0;
            info.BlockedReason = info.IsBlocked ? MakeReason(info.IncompleteTitles) : null;
        }

        if (includeDependents)
        {
            var rows = await context.TaskDependencies.AsNoTracking()
                .Where(d => seeds.Contains(d.DependsOnTaskId))
                .OrderBy(d => d.Id)
                .ToListAsync(cancellationToken);

            var dependentIds = rows.Select(d => d.TaskId).Distinct().ToList();
            var dependentNodes = new Dictionary<int, TaskNode>();
            if (dependentIds.Count > 0)
            {
                var loaded = await context.Tasks.AsNoTracking()
                    .Where(t => dependentIds.Contains(t.Id))
                    .Select(t => new TaskNode(t.Id, t.Title, t.Status, t.GroupId, t.CreatedBy, t.AssignedTo))
                    .ToListAsync(cancellationToken);
                foreach (var row in loaded)
                {
                    dependentNodes[row.Id] = row;
                }
            }

            foreach (var row in rows)
            {
                if (result.TryGetValue(row.DependsOnTaskId, out var info)
                    && dependentNodes.TryGetValue(row.TaskId, out var dependentNode))
                {
                    info.DependentTasks.Add(new
                    {
                        taskId = dependentNode.Id,
                        title = dependentNode.Title,
                        status = dependentNode.Status
                    });
                }
            }
        }

        return result;
    }

    public async Task<TaskDependencyInfo> GetInfoAsync(
        int taskId, bool includeDependents = false, CancellationToken ct = default)
    {
        var infos = await GetInfosAsync(new[] { taskId }, includeDependents, ct);
        return GetOrEmpty(infos, taskId);
    }

    /// <summary>The standard dependency payload returned by every dependency endpoint.</summary>
    public async Task<object> BuildResponseAsync(Models.Task task, int userId, CancellationToken ct = default)
    {
        var info = await GetInfoAsync(task.Id, includeDependents: true, ct);
        var canManage = await CanManageDependenciesAsync(task, userId, ct);

        return new
        {
            taskId = task.Id,
            taskTitle = task.Title,
            status = task.Status,
            isBlocked = info.IsBlocked,
            isEffectivelyCompleted = info.IsEffectivelyCompleted,
            blockedReason = info.BlockedReason,
            dependencyCount = info.DependencyCount,
            completedDependencyCount = info.CompletedDependencyCount,
            effectiveCompletedDependencyCount = info.EffectiveCompletedDependencyCount,
            dependencies = info.Dependencies,
            incompleteDependencies = info.IncompleteDependencies,
            dependentTasks = info.DependentTasks,
            canManageDependencies = canManage
        };
    }

    /// <summary>
    /// Optional Task 4 notifications (existing Notifications table,
    /// Type = "TaskUnblocked"): after a prerequisite completes, tell
    /// the owner/assignee of each dependent that has just become
    /// available. Unread duplicates are suppressed, the completer is
    /// never notified about their own completion, and personal
    /// dependents only ever notify their own creator.
    /// Callers wrap this in try/catch — a notification failure must
    /// never fail the completion itself.
    /// </summary>
    public async Task NotifyUnblockedDependentsAsync(
        int completedTaskId, int completerUserId, CancellationToken ct = default)
    {
        var dependentIds = await context.TaskDependencies.AsNoTracking()
            .Where(d => d.DependsOnTaskId == completedTaskId)
            .Select(d => d.TaskId)
            .Distinct()
            .ToListAsync(ct);
        if (dependentIds.Count == 0)
        {
            return;
        }

        var dependents = await context.Tasks.AsNoTracking()
            .Where(t => dependentIds.Contains(t.Id))
            .ToListAsync(ct);
        var infos = await GetInfosAsync(dependents.Select(t => t.Id).ToList(), false, ct);
        var now = AppClock.Now;

        foreach (var dependent in dependents)
        {
            if (string.Equals(dependent.Status, "Done", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Still blocked by another prerequisite: stay silent.
            if (!infos.TryGetValue(dependent.Id, out var info) || info.IsBlocked)
            {
                continue;
            }

            var receivers = new List<int>();
            if (dependent.GroupId != null && dependent.AssignedTo.HasValue)
            {
                receivers.Add(dependent.AssignedTo.Value);
            }
            receivers.Add(dependent.CreatedBy);

            foreach (var receiverId in receivers.Distinct())
            {
                if (receiverId == completerUserId)
                {
                    continue;
                }

                var alreadyNotified = await context.Notifications.AsNoTracking()
                    .AnyAsync(n => n.TaskId == dependent.Id
                                && n.UserId == receiverId
                                && n.Type == "TaskUnblocked"
                                && !n.IsRead, ct);
                if (alreadyNotified)
                {
                    continue;
                }

                context.Notifications.Add(new Notification
                {
                    TaskId = dependent.Id,
                    UserId = receiverId,
                    SenderId = completerUserId,
                    Type = "TaskUnblocked",
                    Message = $"\"{dependent.Title}\" is now unblocked — all its prerequisites are complete.",
                    IsRead = false,
                    SentAt = now
                });
            }
        }

        await context.SaveChangesAsync(ct);
    }

    // --------------------------------------------------------
    // Helpers for existing list/detail endpoints
    // --------------------------------------------------------

    public static TaskDependencyInfo GetOrEmpty(
        IReadOnlyDictionary<int, TaskDependencyInfo> infos, int taskId)
        => infos.TryGetValue(taskId, out var info) ? info : TaskDependencyInfo.Empty(taskId);

    /// <summary>
    /// Copies each anonymous task object into an ExpandoObject and
    /// adds the dependency fields — lets existing list endpoints
    /// gain isBlocked/blockedReason/etc. without changing their
    /// existing projection or breaking the response shape.
    /// </summary>
    public static List<object> Enrich<TSource>(
        IReadOnlyList<TSource> items,
        Func<TSource, int> idSelector,
        IReadOnlyDictionary<int, TaskDependencyInfo> infos)
    {
        var result = new List<object>(items.Count);
        foreach (var item in items)
        {
            var expando = new ExpandoObject();
            var dict = (IDictionary<string, object>)expando;
            foreach (var property in item!.GetType().GetProperties())
            {
                dict[property.Name] = property.GetValue(item)!;
            }

            var info = GetOrEmpty(infos, idSelector(item));
            dict["isBlocked"] = info.IsBlocked;
            dict["blockedReason"] = info.BlockedReason;
            dict["dependencyCount"] = info.DependencyCount;
            dict["completedDependencyCount"] = info.CompletedDependencyCount;
            dict["effectiveCompletedDependencyCount"] = info.EffectiveCompletedDependencyCount;
            dict["isEffectivelyCompleted"] = info.IsEffectivelyCompleted;
            dict["incompleteDependencies"] = info.IncompleteDependencies;

            result.Add(expando);
        }
        return result;
    }

    private static string MakeReason(IReadOnlyList<string> titles)
        => titles.Count == 1
            ? $"{titles[0]} is not completed."
            : $"Waiting for: {string.Join(", ", titles)}.";

    /// <summary>
    /// Loads tasks + dependency edges for the transitive closure of
    /// the seed tasks (their prerequisites, prerequisites of
    /// prerequisites, …) with two batched queries per level.
    /// </summary>
    private async Task<GraphClosure> LoadClosureAsync(
        IEnumerable<int> seedIds, CancellationToken cancellationToken)
    {
        var nodes = new Dictionary<int, TaskNode>();
        var edges = new Dictionary<int, List<int>>();
        var dependencyIds = new Dictionary<(int, int), int>();

        var requested = new HashSet<int>(seedIds);
        var tasksLoaded = new HashSet<int>();
        var edgesLoadedFor = new HashSet<int>();

        while (true)
        {
            var taskIdsToLoad = requested.Where(id => !tasksLoaded.Contains(id)).ToList();
            var edgeTaskIdsToLoad = requested.Where(id => !edgesLoadedFor.Contains(id)).ToList();
            if (taskIdsToLoad.Count == 0 && edgeTaskIdsToLoad.Count == 0)
            {
                break;
            }

            if (taskIdsToLoad.Count > 0)
            {
                var rows = await context.Tasks.AsNoTracking()
                    .Where(t => taskIdsToLoad.Contains(t.Id))
                    .Select(t => new TaskNode(t.Id, t.Title, t.Status, t.GroupId, t.CreatedBy, t.AssignedTo))
                    .ToListAsync(cancellationToken);
                foreach (var row in rows)
                {
                    nodes[row.Id] = row;
                }
                // Missing ids stay absent from `nodes` (= deleted task)
                // and are still marked loaded so the loop terminates.
                foreach (var id in taskIdsToLoad)
                {
                    tasksLoaded.Add(id);
                }
            }

            if (edgeTaskIdsToLoad.Count > 0)
            {
                var depRows = await context.TaskDependencies.AsNoTracking()
                    .Where(d => edgeTaskIdsToLoad.Contains(d.TaskId))
                    .OrderBy(d => d.Id)
                    .ToListAsync(cancellationToken);

                foreach (var row in depRows)
                {
                    if (!edges.TryGetValue(row.TaskId, out var list))
                    {
                        list = new List<int>();
                        edges[row.TaskId] = list;
                    }
                    list.Add(row.DependsOnTaskId);
                    dependencyIds[(row.TaskId, row.DependsOnTaskId)] = row.Id;
                    requested.Add(row.DependsOnTaskId);
                }

                foreach (var id in edgeTaskIdsToLoad)
                {
                    edgesLoadedFor.Add(id);
                }
            }
        }

        return new GraphClosure(nodes, edges, dependencyIds);
    }
}
