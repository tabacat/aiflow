using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Queue.Dispatch;

/// <summary>The queue pass: <see cref="Tick"/> over the tasks of the project.</summary>
public partial class Dispatcher
{
    /// <summary>
    /// One pass of the queue. Returns the events of the pass. Throws <see cref="TaskErrors"/> when some tasks failed
    /// with an error in the aiflow code: the other tasks were handled and the state is saved. With
    /// <paramref name="localOnly"/>, skips periodic GitHub/git polling and only advances tasks with local activity
    /// before scheduling.
    /// </summary>
    public List<JsonObject> Tick(bool localOnly = false)
    {
        Events = [];
        ReadHolds();
        Cfg = Store.Config();
        Q = Store.Queue();
        var missing = (Gh as MissingTool)?.Error;
        if (missing is not null)
        {
            // no gh (a project without GitHub): the commands of the panel and of the server still run, and the service
            // shows the failed pass with its cause
            Tasks = Store.Tasks();
            ById = ByIdOf(Tasks);
            ProcessCommands(ById);
            CheckPauseTimer();
            Store.SaveQueue(Q);
            throw new AiflowError(missing.Message);
        }

        try
        {
            Sessions = Clis.Sessions().ToDictionary(x => x.Key, x => x.Value);
        }
        catch (AiflowError e)
        {
            Emit(null, "error", Lang.L($"не удалось прочитать состояние сессий: {e.Message}",
                $"could not read the session states: {e.Message}"));
            Store.SaveQueue(Q);
            return Events;
        }

        var tasks = Tasks = Store.Tasks();
        var byId = ById = ByIdOf(tasks);
        AddOldSessions(tasks);
        List<JsonObject> tasksToTick;
        if (!localOnly)
        {
            Gh.Prefetch(tasks.Where(t => !TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty))
                .Select(t => (int)(JsonRead.Int(t["pr"]) ?? 0)));
            RecordPrStates(tasks);
            BackfillLines(tasks);
            BackfillKinds(tasks);
            ProcessCommands(byId);
            CheckPauseTimer();
            ResumeAfterLimit(tasks);
            ResumeAfterNetwork(tasks);
            CheckBase();
            CheckBaseCi();
            CheckCd();
            CheckRunners();
            CheckGithub();
            tasksToTick = tasks;
        }
        else
        {
            var touched = ProcessCommands(byId);
            CheckPauseTimer();
            ResumeAfterLimit(tasks);
            ResumeAfterNetwork(tasks);
            if (JsonRead.Truthy((JsonRead.Or(Q["base_fix"], null) as JsonObject)?["wanted"])
                || Q.ContainsKey("workflow_started_at"))
            {
                CheckBaseCi(skipManual: true);
            }

            tasksToTick = [.. tasks.Where(t => IsLocallyActive(t, touched))];
            var prs = tasksToTick
                .Where(t => !TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty))
                .Select(t => (int)(JsonRead.Int(t["pr"]) ?? 0))
                .Where(n => n > 0)
                .ToList();
            if (prs.Count > 0)
            {
                Gh.Prefetch(prs);
                RecordPrStates(tasksToTick);
            }
        }

        Dropping = tasks.Any(t => JsonRead.Truthy((JsonRead.Or(t["worktree_drop"], null) as JsonObject)?["at"]));
        AfterMerging = tasks.Any(t => JsonRead.Or(t["after_merge"], null) is JsonObject am && JsonRead.Truthy(am["at"])
            && !JsonRead.Truthy(am["status"]));
        var crashed = new List<string>();
        foreach (var t in tasksToTick)
        {
            try
            {
                TickTask(t);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // an error in the aiflow code on one task does not stop the other tasks of the project
                crashed.Add(TaskCrashed(t, e));
            }
        }

        var pauses = JsonRead.Or(Q["pauses"], null) as JsonObject ?? [];
        if (TaskStates.QueuePauses(pauses).Count == 0)
        {
            // A red base branch holds only review and merge: planning and implementation go on. The task that
            // repairs the branch is not held by it either.
            Schedule(tasks, [.. tasks.Where(t => TaskStates.BlockingPauses(pauses, t).Count == 0)]);
        }

        SaveHolds(tasks);
        CollectUsage(tasks);
        SyncSearchGuard(tasks);
        CollectCoordinatorUsage();
        CheckBatchDone(tasks);
        Store.SaveQueue(Q);
        if (crashed.Count > 0)
        {
            throw new TaskErrors(string.Join("; ", crashed), Events);
        }

        return Events;
    }

    // Tasks with local activity to advance during a fast localOnly pass (skipping untouched waiting/external tasks).
    private bool IsLocallyActive(JsonObject t, HashSet<string> touched)
    {
        var id = JsonRead.Str(t["id"]);
        if (touched.Contains(id))
        {
            return true;
        }

        if (JsonRead.Or(t["after_merge"], null) is JsonObject am && JsonRead.Truthy(am["at"]) && !JsonRead.Truthy(am["status"]))
        {
            return true;
        }

        var st = JsonRead.AsString(t["state"]) ?? "new";
        if (TaskStates.Terminal.Contains(st))
        {
            return false;
        }

        if (st is "new" or "approved" or "plan_check")
        {
            return true;
        }

        if (st == "plan_review" && (TaskApproval.Of(t).Plan || TaskStates.IsAutoApproved(t)))
        {
            return true;
        }

        if (JsonRead.Truthy(t["retry_requested"]) || JsonRead.Truthy(t["launching"]))
        {
            return true;
        }

        if (JsonRead.Or(t[TaskKeys.PathsToTell], null) is JsonArray paths && paths.Count > 0)
        {
            return true;
        }

        if (Amendments.Active(t).Any(a => !JsonRead.Truthy(a["delivered_at"]) && a["held"] is not JsonObject))
        {
            return true;
        }

        if (Store.Report(id) is { } rep && JsonRead.AsString(rep["rid"]) is { Length: > 0 } rid
            && rid != JsonRead.AsString(t["report_seen"]))
        {
            return true;
        }

        switch (st)
        {
            case "planning":
            case "discussing":
            case "goal_working":
                return Cur(t, "planner") is { } planner && SState(planner) != "working";
            case DesignStage.State:
                return Cur(t, DesignStage.Role) is { } designer && SState(designer) != "working";
            case "in_progress":
                return Cur(t, "worker") is { } worker && SState(worker) != "working";
            case TaskStates.AgentWorking:
                return Cur(t, Agent) is not { } agent || SState(agent) != "working";
            case "ready":
                return ReviewRunning(t);
            case "in_review":
                if (t["auto_review"] is JsonObject info)
                {
                    if (Store.Review(id) is JsonObject rv && JsonRead.Truthy(rv["status"]))
                    {
                        return true;
                    }

                    return ProcessInfo.OwnerAlive(info) == 0;
                }

                return Cur(t, "worker") is { } rw && SState(rw) is not ("working" or null);
            case "needs_human":
                if (t["human_watch"] is JsonObject hw && !TaskStates.IsAgent(t))
                {
                    var role = JsonRead.AsString(hw["role"]) ?? "worker";
                    return Cur(t, role) is { } watched && SState(watched) == "working"
                        && JsonRead.AsString(hw["state"]) != "working";
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>One task in the pass: the cleanup after the end of the task and a step by its stage.</summary>
    public void TickTask(JsonObject t)
    {
        var id = JsonRead.Str(t["id"]);
        if (RunAfterMerge(t) | DropFiles(t))
        {
            Store.SaveTask(t);
        }

        CheckServes(t); // before the worktree is removed: the server holds its files
        var terminal = TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty);
        if (terminal && WorktreeReturned(t))
        {
            Store.SaveTask(t);
        }

        if (terminal && !JsonRead.Truthy(t["worktree_dropped"]) && PendingReopen(t) is null) // a new report reopens the task: keep its worktree
        {
            try
            {
                if (DropWorktree(t))
                {
                    Store.SaveTask(t);
                }
            }
            catch (IOException e)
            {
                Store.Log(id, new JsonObject { ["worktree_drop_error"] = e.Message });
            }
        }

        if (terminal && JsonRead.Truthy(t["cleaned"]))
        {
            return;
        }

        try
        {
            FillSessionIds(t);
            ResolveLaunching(t);
            if (JsonRead.Truthy(t["hold"]) && !TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty))
            {
                // the task is paused: the queue does not move it: reports, review, wakes wait for "Continue".
                // A merged PR is a fact: the task becomes merged without "Continue"
                var seen = JsonRead.Truthy(t["pr"]) ? Gh.Seen(PrNumber(t)) : null;
                if (seen is not null && JsonRead.AsString(seen["state"]) == "MERGED")
                {
                    FinishMerged(t);
                }
                else
                {
                    HoldAutoMerge(t);
                }

                Store.SaveTask(t);
                return;
            }

            RetireForks(t);
            SetupWorktree(t);
            ForgetAnsweredWait(t);
            Advance(t);
        }
        catch (AiflowError e)
        {
            Store.Log(id, new JsonObject { ["error"] = e.Message });
            Emit(t, "error", $"{id}: {e.Message}", key: $"err:{Head(e.Message, 60)}");
        }

        Store.SaveTask(t);
    }

    /// <summary>
    /// The task failed with an error in the aiflow code (not <see cref="AiflowError"/>); returns the line about it for
    /// the result of the pass. The task goes back to its state on disk, as if the pass did not touch it: the rest of
    /// the pass (schedule, usage) works with the other tasks, not with a half-changed one.
    /// </summary>
    public string TaskCrashed(JsonObject t, Exception e)
    {
        var tid = JsonRead.Truthy(t["id"]) ? JsonRead.Str(t["id"]) : "?";
        var why = Head($"{e.GetType().Name}: {e.Message}", 300);
        var key = (Root, tid);
        if (!Crashed.TryGetValue(key, out var known) || known != why)
        {
            // the trace once for a cause, not in each pass
            Crashed[key] = why;
            try
            {
                Store.Log(tid, new JsonObject { ["crash"] = why, ["traceback"] = Tail(e.ToString(), 4000) });
            }
            catch (Exception) // the log is a convenience: the pass goes on
            {
            }
        }

        RestoreTask(t);
        return Lang.L($"задача {tid}: ошибка в коде Takt ({why}); остальные задачи идут, трассировка — "
            + $".takt/{tid}/log.jsonl", $"task {tid}: an error in the Takt code ({why}); the other tasks go "
            + $"on, the traceback is in .takt/{tid}/log.jsonl");
    }

    // the task as it is on disk; it stays as it is when the file cannot be read
    private void RestoreTask(JsonObject t)
    {
        JsonObject? saved;
        try
        {
            saved = Store.Task(JsonRead.Str(t["id"]));
        }
        catch (Exception)
        {
            saved = null;
        }

        if (saved is not null && saved.Count > 0)
        {
            t.Clear();
            foreach (var (k, v) in saved)
            {
                t[k] = v?.DeepClone();
            }
        }
    }

    /// <summary>
    /// The step of the task by its stage. Tests override it to make a task fail with an error in the aiflow code.
    /// </summary>
    protected internal virtual void Advance(JsonObject t)
    {
        var st = JsonRead.AsString(t["state"]) ?? "new";
        if (st == "needs_human")
        {
            WatchStop(t);
        }

        if (JsonRead.Truthy(t["retry_requested"]) && st == "needs_human"
            && !(JsonRead.Truthy(t["pr"]) && JsonRead.AsString(Gh.Seen(PrNumber(t))?["state"]) == "MERGED")) // the stage finishes a merged one
        {
            if (!HeldRetry(t))
            {
                DoRetry(t);
            }
            else if (ContinuedByHuman(t))
            {
                NotHeld(t); // the user went on with the session in its chat: that is the retry
                t["retry_requested"] = false;
            }

            return;
        }

        if (st != "needs_human" && JsonRead.Truthy(t["retry_requested"]) && RetryInStage(t, st))
        {
            return;
        }

        if (TellPaths(t) || HandleAmendments(t))
        {
            return; // the session was just woken with an amendment: its snapshot in this pass is old
        }

        switch (st)
        {
            case "new":
                AdvNew(t);
                break;
            case "planning":
                AdvPlanning(t);
                break;
            case DesignStage.State:
                AdvDesigning(t);
                break;
            case "plan_check":
                AdvPlanCheck(t);
                break;
            case "plan_review":
                AdvPlanReview(t);
                break;
            case "approved":
                AdvApproved(t);
                break;
            case "in_progress":
                AdvInProgress(t);
                break;
            case "ready":
                AdvReady(t);
                break;
            case "in_review":
                AdvInReview(t);
                break;
            case "needs_human":
                AdvNeedsHuman(t);
                break;
            case "discussing":
                AdvDiscussing(t);
                break;
            case "answered":
                AdvAnswered(t);
                break;
            case "goal_working":
                AdvGoalWorking(t);
                break;
            case "goal_waiting":
                AdvGoalWaiting(t);
                break;
            case TaskStates.AgentWorking:
                AdvAgentWorking(t);
                break;
            case TaskStates.AgentChecking:
                AdvAgentChecking(t);
                break;
            case "merged":
                AdvMerged(t);
                break;
            case "done":
                AdvDone(t);
                break;
            case "cancelled":
                AdvCancelled(t);
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// Removes the reasons to pause. The queue goes on when no reason that holds the whole queue is left.
    /// </summary>
    public void Unpause(IEnumerable<string> reasons, string text)
    {
        var pauses = SetDefaultObject(Q, "pauses");
        var gone = reasons.Where(r => pauses.Remove(r)).ToList();
        if (gone.Count == 0)
        {
            return;
        }

        Store.SyncQueue(Q);
        var left = TaskStates.QueuePauses(pauses);
        if (left.Count > 0)
        {
            Emit(null, "pause_kept", Lang.L($"{text}; очередь всё ещё на паузе: {string.Join(", ", left)}",
                $"{text}; the queue is still paused: {string.Join(", ", left)}"));
        }
        else
        {
            // what is left holds only review and merge: a red base branch, runners offline, a GitHub outage
            var why = string.Join(", ", pauses.Select(p => TaskStates.PauseNames.TryGetValue(p.Key, out var name) ? name : p.Key));
            Emit(null, "unpaused", text + (why.Length > 0
                ? Lang.L($"; ревью и мерж ждут: {why}", $"; review and merge wait: {why}")
                : string.Empty));
        }
    }

    private static Dictionary<string, JsonObject> ByIdOf(List<JsonObject> tasks)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var t in tasks)
        {
            byId[JsonRead.Str(t["id"])] = t;
        }

        return byId;
    }
}
