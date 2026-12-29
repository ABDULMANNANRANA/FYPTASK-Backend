namespace TODOLISTAPI.Services;

/// <summary>
/// ============================================================
/// DEPENDENCY GRAPH — pure logic, no EF Core, no database.
/// ============================================================
///
/// This static class holds the two algorithms Task 4 needs, kept
/// free of persistence so they can be reasoned about (and unit
/// tested) in isolation. TaskDependencyService loads the graph
/// rows for the relevant tasks and then calls these helpers.
///
/// Graph convention used everywhere in this feature:
///   edges[taskId] = the tasks taskId DEPENDS ON (its prerequisites)
/// following an edge therefore means "must be completed before".
///
/// No depth limit is imposed anywhere: chains may be arbitrarily
/// long. Both algorithms are O(V + E) over the loaded closure and
/// are cycle-safe even if the stored data somehow contained a
/// cycle (visiting-set / memoisation below), so a corrupt graph
/// degrades to "not completed" instead of hanging a request.
/// ============================================================
public static class DependencyGraph
{
    /// <summary>
    /// Would adding "taskId depends on each of proposedPrerequisiteIds"
    /// create a cycle?
    ///
    /// A cycle through the new edges exists iff taskId itself is
    /// reachable from any proposed prerequisite by following
    /// depends-on edges (prerequisite-of-prerequisite-of-…).
    /// taskId's own outgoing edges are deliberately NOT followed:
    /// reaching taskId already proves the cycle
    /// (taskId → prerequisite → … → taskId), and for a PUT/replace
    /// the old outgoing edges of taskId are being discarded anyway.
    /// Self-dependency is reported as a cycle here as well.
    /// </summary>
    public static bool WouldCreateCycle(
        IReadOnlyDictionary<int, IReadOnlyCollection<int>> dependsOnByTask,
        int taskId,
        IEnumerable<int> proposedPrerequisiteIds)
    {
        var proposed = proposedPrerequisiteIds.Distinct().ToList();
        if (proposed.Contains(taskId))
        {
            return true;
        }

        var visited = new HashSet<int>();
        var pending = new Stack<int>(proposed);

        while (pending.Count > 0)
        {
            var current = pending.Pop();

            if (current == taskId)
            {
                return true;
            }

            if (!visited.Add(current))
            {
                continue;
            }

            if (dependsOnByTask.TryGetValue(current, out var next))
            {
                foreach (var prerequisiteId in next)
                {
                    pending.Push(prerequisiteId);
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Is a task *effectively* completed?
    ///
    /// Effective completion is recursive:
    ///   stored Status == "Done"
    ///   AND every prerequisite is effectively completed.
    ///
    /// The recursion is what makes Rule 5 (reopening) work without
    /// touching any stored status: if A is reopened (Done → Pending)
    /// then B (stored Done, depends on A) is no longer effectively
    /// completed, so C (depends on B) is correctly blocked again —
    /// B's stored "Done" is preserved, only its effective
    /// availability changed. A missing/deleted prerequisite counts
    /// as not completed.
    /// </summary>
    public static bool IsEffectivelyCompleted(
        int taskId,
        IReadOnlyDictionary<int, string?> statusByTaskId,
        IReadOnlyDictionary<int, IReadOnlyCollection<int>> dependsOnByTask,
        Dictionary<int, bool> memo,
        HashSet<int> visiting)
    {
        if (memo.TryGetValue(taskId, out var cached))
        {
            return cached;
        }

        if (!statusByTaskId.TryGetValue(taskId, out var status))
        {
            memo[taskId] = false;
            return false;
        }

        // -------- EXPIRED prerequisites are removed, not satisfied --------
        // An expired prerequisite cannot stay linked: the link would block
        // the dependent task forever. TaskExpiryService therefore DELETES
        // such links (and records the removal in TaskDependencyLogs so it
        // still shows in the task's dependency history). Expired is
        // deliberately NOT treated as "satisfied" here — after the sweep
        // there is simply no link left to consider.
        if (!string.Equals(status, "Done", StringComparison.OrdinalIgnoreCase))
        {
            memo[taskId] = false;
            return false;
        }

        // A cycle in stored data should be impossible (the API
        // prevents creating one), but never loop forever on it:
        // treat the back-edge as "not completed".
        if (!visiting.Add(taskId))
        {
            return false;
        }

        var allPrerequisitesCompleted = true;

        if (dependsOnByTask.TryGetValue(taskId, out var prerequisites))
        {
            foreach (var prerequisiteId in prerequisites)
            {
                if (!IsEffectivelyCompleted(
                        prerequisiteId, statusByTaskId, dependsOnByTask, memo, visiting))
                {
                    allPrerequisitesCompleted = false;
                    break;
                }
            }
        }

        visiting.Remove(taskId);
        memo[taskId] = allPrerequisitesCompleted;
        return allPrerequisitesCompleted;
    }

    /// <summary>
    /// Convenience wrapper with a fresh memo — for callers that
    /// only need one answer (the service memoises per request when
    /// it builds info for many tasks at once).
    /// </summary>
    public static bool IsEffectivelyCompleted(
        int taskId,
        IReadOnlyDictionary<int, string?> statusByTaskId,
        IReadOnlyDictionary<int, IReadOnlyCollection<int>> dependsOnByTask)
        => IsEffectivelyCompleted(
            taskId, statusByTaskId, dependsOnByTask,
            new Dictionary<int, bool>(), new HashSet<int>());
}
