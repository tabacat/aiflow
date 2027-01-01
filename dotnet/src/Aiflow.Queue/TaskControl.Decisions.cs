using System.Text.Json.Nodes;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.Queue;

/// <summary>How far the PR of a task is from the merge, for a plugin that asks for it.</summary>
public enum MergeWay
{
    /// <summary>The task stopped at the review or the merge, and a request can send it on.</summary>
    Stopped,

    /// <summary>The PR waits for the review, is in it, or a retry is asked for already.</summary>
    OnItsWay,

    /// <summary>A request is refused.</summary>
    NotPossible,
}

/// <summary>
/// The answer of <see cref="TaskControl.CheckMerge"/>. <paramref name="Stop"/>: the code of the stop when the task waits for
/// the user. <paramref name="LimitReached"/>: only the number of the requests is in the way.
/// </summary>
public sealed record MergeOutlook(MergeWay Way, string? Stop = null, string? Why = null, bool LimitReached = false);

/// <summary>The decisions that a plugin can make in place of the user: a plan, protected paths, the way to the merge.</summary>
public static partial class TaskControl
{
    /// <summary>How many times plugins can send one task on to the merge until the user retries it.</summary>
    public const int PluginRetryMax = 3;

    /// <summary>
    /// Approves the plan of the task now: the label on its PR and the mark that the queue pass reads. With
    /// <paramref name="planAt"/> only the plan of that time, checked again under the lock of the pass; when a pass holds the
    /// lock, the approval goes into the queue through <paramref name="queueOrApply"/> and the result is true. A plugin
    /// (<paramref name="plugin"/>) always names the plan, and a plan that is approved already stays as it is.
    /// </summary>
    public static bool ApprovePlan(Store store, string tid, IPlanGh gh, Action<JsonObject> queueOrApply, string planAt = "",
        Actor? plugin = null, TimeProvider? clock = null)
    {
        var given = planAt.Length > 0 || plugin is not null;
        if (plugin is not null && HasApprovedPlan(store.Task(tid), planAt))
        {
            return false;
        }

        if (given)
        {
            RequirePlan(store, store.Task(tid), planAt, plugin);
        }

        // Open questions of the planner: refused with their list. A label cannot be taken back quietly, so for a given plan
        // it waits for the check under the lock.
        PlanApproval.ApprovePlan(store, tid, gh, checkOnly: given);

        // The label is set; the queue pass that sees it comes seconds later. Mark the plan approved now, as the pass does
        // (AdvPlanReview takes the label or this mark), so the panel does not wait for the pass.
        // Under the lock of the queue pass: a pass keeps its own copy of the tasks and saves it at the end, it would
        // erase the mark. When the pass runs long, the mark is skipped: the label is set, the next pass approves.
        var tickLock = new FileLock(Path.Combine(store.Runs, "tick.lock"), staleMinutes: 15, clock);
        if (!tickLock.Acquire(20))
        {
            if (given)
            {
                // the pass that holds the lock can bring a new plan: the next one checks it
                var cmd = new JsonObject { ["cmd"] = "approve", ["id"] = tid, ["plan_at"] = planAt };
                queueOrApply(plugin?.Sign(cmd) ?? cmd);
            }

            return given;
        }

        try
        {
            if (plugin is not null)
            {
                ApproveByPlugin(store, store.Task(tid), gh, planAt, plugin, clock);
                return false;
            }

            if (given)
            {
                NotifiedVersion.RequirePlan(store, store.Task(tid), planAt);
                PlanApproval.ApprovePlan(store, tid, gh);
            }

            if (store.Task(tid) is { } task && JsonRead.AsString(task["state"]) == "plan_review")
            {
                TaskApproval.Of(task).GrantPlan();
                store.SaveTask(task);
            }
        }
        finally
        {
            tickLock.Release();
        }

        return false;
    }

    /// <summary>
    /// The approval by a plugin under the lock of the queue pass, with all checks: the label, the mark and the record. A plan
    /// that is approved already changes nothing.
    /// </summary>
    internal static void ApproveByPlugin(Store store, JsonObject? t, IPlanGh gh, string planAt, Actor plugin, TimeProvider? clock)
    {
        if (t is null || HasApprovedPlan(t, planAt))
        {
            return;
        }

        RequirePlan(store, t, planAt, plugin);
        PlanApproval.ApprovePlan(store, JsonRead.Str(t["id"]), gh);
        TaskApproval.Of(t).GrantPlan();
        plugin.Record(store, t, "одобрил план", "approved the plan", clock);
    }

    private static bool HasApprovedPlan(JsonObject? t, string planAt) =>
        t is not null && TaskApproval.Of(t).Plan && JsonRead.AsString(t[TaskKeys.PlanAt]) == planAt;

    private static void RequirePlan(Store store, JsonObject? t, string planAt, Actor? plugin)
    {
        TaskStates.NotForAgent(t);
        if (plugin is not null && t is not null && TaskStates.IsDirect(t))
        {
            throw new AiflowError(L("задача идёт без плана: одобрять нечего", "the task has no plan: there is nothing to approve"));
        }

        NotifiedVersion.RequirePlan(store, t, planAt);
    }

    /// <summary>
    /// A plugin allows the task protected paths that it asks for. A task that stopped for its paths is retried when nothing it
    /// asks for is left; a task with another stop only gets the paths. Returns the new paths, and true when a pass holds the
    /// lock and the permission went into the queue.
    /// </summary>
    public static (List<string> Added, bool Queued) AllowPathsByPlugin(Store store, string tid, IEnumerable<string> paths, Actor plugin,
        Action<JsonObject> queueOrApply, TimeProvider? clock = null)
    {
        var clean = ProtectedPaths.CleanPaths(paths);
        var t = OpenTask(store, tid);
        var added = ProtectedPaths.NewForPlugin(store, t, clean, store.Config());
        if (added.Count == 0)
        {
            return (added, false);
        }

        var tickLock = new FileLock(Path.Combine(store.Runs, "tick.lock"), staleMinutes: 15, clock);
        if (!tickLock.Acquire(3))
        {
            var cmd = new JsonObject { ["cmd"] = "allow_paths", ["id"] = tid, ["paths"] = Strings(clean) };
            if (JsonRead.AsString(t["state"]) == "needs_human")
            {
                cmd["stop_at"] = t[TaskKeys.StateAt]?.DeepClone(); // the task goes on only from this stop
            }

            queueOrApply(plugin.Sign(cmd));
            return (added, true);
        }

        JsonObject? next;
        try
        {
            t = OpenTask(store, tid);
            var cfg = store.Config();
            added = ProtectedPaths.ApplyPluginPaths(store, t, clean, cfg, plugin, clock);
            next = added.Count == 0 ? null
                : JsonRead.AsString(t["state"]) != "needs_human"
                    ? ProtectedPaths.WaitsForWorker(t)
                        ? null
                        : new JsonObject { ["cmd"] = "paths_allowed", ["id"] = tid, ["paths"] = Strings(added) }
                : HasItsPaths(store, t, cfg)
                    ? plugin.Sign(new JsonObject
                    {
                        ["cmd"] = "retry",
                        ["id"] = tid,
                        ["stop_at"] = t[TaskKeys.StateAt]?.DeepClone(),
                        ["reason"] = "paths",
                    })
                : null;
        }
        finally
        {
            tickLock.Release();
        }

        if (next is not null)
        {
            queueOrApply(next);
        }

        return (added, false);
    }

    /// <summary>The task stopped for its protected paths and has all that it asked for.</summary>
    internal static bool HasItsPaths(Store store, JsonObject t, JsonObject cfg) =>
        TaskHistory.StopCode(t) == "paths"
        && ProtectedPaths.WantedPaths(t, store.Review(JsonRead.Str(t["id"])) as JsonObject, cfg).Count == 0;

    private static JsonObject OpenTask(Store store, string tid)
    {
        var t = store.Task(tid) ?? throw new AiflowError(L($"нет задачи {tid}", $"no task {tid}"));
        if (TaskStates.Terminal.Contains(JsonRead.Str(t["state"])))
        {
            throw new AiflowError(L($"задача {tid} уже завершена", $"task {tid} is already finished"));
        }

        TaskStates.NotForAgent(t);
        return t;
    }

    /// <summary>
    /// Whether a plugin can send the task on to the merge, by the task alone: GitHub is asked by the caller.
    /// <paramref name="pending"/>: the commands that the queue has not applied yet.
    /// </summary>
    public static MergeOutlook CheckMerge(JsonObject t, IEnumerable<JsonNode?> pending)
    {
        var state = JsonRead.AsString(t["state"]) ?? string.Empty;
        if (TaskStates.Terminal.Contains(state))
        {
            return No(L("задача уже завершена", "the task is already finished"));
        }

        if (state is "ready" or "in_review")
        {
            return new MergeOutlook(MergeWay.OnItsWay);
        }

        if (state != "needs_human")
        {
            return No(L("задача ещё не дошла до ревью", "the task has not reached the review yet"));
        }

        var code = TaskHistory.StopCode(t);
        MergeOutlook No(string why, string? stop = null, bool limit = false) => new(MergeWay.NotPossible, stop, why, limit);
        if (!JsonRead.Truthy(t["pr"]))
        {
            return No(L("у задачи нет PR", "the task has no PR"), code);
        }

        if (JsonRead.AsString(TaskHistory.LastStop(t)?["from"]) is not ("ready" or "in_review"))
        {
            return No(L("задача остановилась не на ревью и не на мерже", "the task did not stop at the review or the merge"), code);
        }

        if (!HumanCodes.MergeRetries.Contains(code))
        {
            var text = HumanCodes.Codes.TryGetValue(code, out var known) ? known : code;
            return No(L($"остановку решает только человек: {text}", $"only the user decides this stop: {text}"), code);
        }

        if (JsonRead.Truthy(t[TaskKeys.RetryRequested]) || pending.OfType<JsonObject>().Any(c =>
            JsonRead.AsString(c["cmd"]) == "retry" && JsonRead.AsString(c["id"]) == JsonRead.AsString(t["id"])))
        {
            return new MergeOutlook(MergeWay.OnItsWay, code);
        }

        if (JsonRead.Truthy(t[TaskKeys.GoalStop]))
        {
            return No(L("остановку решает Takt или сессия цели", "Takt or the goal session decides this stop"), code);
        }

        if (JsonRead.Truthy(t[TaskKeys.Hold]))
        {
            return No(L("задача на паузе", "the task is paused"), code);
        }

        return (JsonRead.Int(t[TaskKeys.PluginRetries]) ?? 0) >= PluginRetryMax
            ? No(L($"плагины уже отправляли задачу дальше {PluginRetryMax} раза: теперь её повторяет человек",
                $"plugins have sent the task on {PluginRetryMax} times already: now the user retries it"), code, limit: true)
            : new MergeOutlook(MergeWay.Stopped, code);
    }

    /// <summary>The open PR of the task and its last commit, from GitHub.</summary>
    /// <exception cref="AiflowError">GitHub does not answer.</exception>
    public static (bool Open, string Head) PrHead(JsonObject t, IPlanGh gh)
    {
        var pr = gh.Pr((int)(JsonRead.Int(t["pr"]) ?? 0), "state,headRefOid");
        return (JsonRead.AsString(pr["state"]) == "OPEN", JsonRead.AsString(pr["headRefOid"]) ?? string.Empty);
    }

    /// <summary><see cref="AiflowError"/> when the PR is closed or its last commit is not <paramref name="commit"/>.</summary>
    public static void RequireHead(JsonObject t, IPlanGh gh, string commit)
    {
        var (open, head) = PrHead(t, gh);
        if (!open)
        {
            throw new AiflowError(PrClosed);
        }

        if (head.Length == 0 || !head.Equals(commit, StringComparison.OrdinalIgnoreCase))
        {
            throw new AiflowError(L("в PR другой коммит: посмотрите его и попросите снова", "the PR has another commit: look at it and ask again"));
        }
    }

    /// <summary>Why a closed PR does not go on.</summary>
    public static string PrClosed => L("PR закрыт", "the PR is closed");
}
