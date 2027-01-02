using System.Text.Json.Nodes;
using Aiflow.Core;
using P = Aiflow.Queue.Prompts.Prompts;

namespace Aiflow.Queue.Dispatch;

/// <summary>
/// A run of an agent of an app plugin (kind agent): the checks before, one session, the checks after. The queue alone moves
/// the task. A check itself runs in the service, outside the pass: the queue asks for it in the task
/// (<c>agent_run.check</c>) and finds the outcome in the files of the run (<see cref="AgentRunFiles.Check"/>).
/// </summary>
public partial class Dispatcher
{
    private const string Agent = TaskStates.AgentKind;

    /// <summary>A session whose tools have not started: how many minutes after its turn it is given up.</summary>
    private const double ServerWait = 1;

    /// <summary>What a launch of a plugin agent has besides the first message.</summary>
    private sealed record AgentStart(AgentRun Run, string Secret, string System);

    private AgentRunFiles RunFiles(JsonObject t) => AgentRunFiles.Of(Store, JsonRead.Str(t["id"]));

    private static JsonObject RunOf(JsonObject t) => SetDefaultObject(t, TaskKeys.AgentRun);

    /// <summary>A new run that got a slot: the checks before the work first.</summary>
    private void BeginAgent(JsonObject t)
    {
        if (RunFiles(t).Run() is { Before.Count: > 0 })
        {
            AskCheck(t, AgentCheckOutcome.Before);
            Store.SaveTask(t);
        }
        else
        {
            StartAgent(t);
        }
    }

    /// <summary>The checks before the work passed: the agent starts. It keeps the slot that it has.</summary>
    private void StartChecked(JsonObject t)
    {
        if (RunOf(t)["check"] is JsonObject check && JsonRead.AsString(check["phase"]) == AgentCheckOutcome.Before
            && RunFiles(t).Check(Count(check, "n"))?.Outcome == AgentCheckOutcome.Passed)
        {
            StartAgent(t);
        }
    }

    /// <summary>
    /// Starts the session. The task is in <see cref="TaskStates.AgentWorking"/> on disk before it, so that the first call
    /// of the agent is not refused; a failed start leaves the task as it was.
    /// </summary>
    private void StartAgent(JsonObject t)
    {
        var files = RunFiles(t);
        if (files.Run() is not { } run || Instructions(files) is not { } instructions)
        {
            Damaged(t);
            Store.SaveTask(t);
            return;
        }

        var (model, effort) = AgentModel(t);
        if (HeldLaunch(t, Agent, model))
        {
            return;
        }

        // the hash is on disk before the start: a session whose answer was lost is adopted later and must be able to call
        var start = new AgentStart(run, files.NewSession(), P.AgentSystem(run, instructions));
        RunOf(t).Remove("no_server_at");
        string[] keys = [TaskKeys.State, TaskKeys.StateAt, TaskKeys.History, TaskKeys.Stations];
        var before = keys.ToDictionary(k => k, k => t[k]?.DeepClone());
        SetState(t, TaskStates.AgentWorking);
        if (!Launch(t, Agent, P.AgentInput(JsonRead.AsString(t["text"]) ?? string.Empty), model, effort, null, start))
        {
            foreach (var (key, value) in before)
            {
                if (value is null)
                {
                    t.Remove(key);
                }
                else
                {
                    t[key] = value;
                }
            }
        }

        Store.SaveTask(t);
    }

    private static string? Instructions(AgentRunFiles files)
    {
        try
        {
            return File.ReadAllText(files.InstructionsPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // the model and the effort of the run; empty: the default of its CLI
    private static (JsonNode? Model, JsonNode? Effort) AgentModel(JsonObject t) =>
        (JsonRead.Or(RunOf(t)["model"], null), JsonRead.Or(RunOf(t)["effort"], null));

    // the service sees the request after this pass; a repeated check has a new number, and "id" is unique over all runs of this task id
    private void AskCheck(JsonObject t, string phase)
    {
        var run = RunOf(t);
        run["check"] = new JsonObject
        {
            ["n"] = Count(run["check"] as JsonObject, "n") + 1,
            ["phase"] = phase,
            ["at"] = Iso(),
            ["id"] = Guid.NewGuid().ToString("N"),
        };
        SetState(t, TaskStates.AgentChecking);
    }

    /// <summary>The agent works: what follows from the end of its turn, the first rule that fits.</summary>
    private void AdvAgentWorking(JsonObject t)
    {
        if (JsonRead.Truthy(t["launching"]))
        {
            return;
        }

        var files = RunFiles(t);
        var e = Cur(t, Agent);
        if (files.Run() is not { } run)
        {
            StopSession(e);
            Damaged(t);
            return;
        }

        if (e is null)
        {
            SetState(t, "new", Lang.L("сессия не началась", "the session did not start"));
            return;
        }

        var st = SState(e);
        if (st is null && AgeMinutes(JsonRead.Or(e["resumed_at"], e["started_at"])) <= 10)
        {
            return; // just started: the session map of this pass can be older
        }

        if (st == "working")
        {
            if (!TimeIsOver(t, run, e))
            {
                StartupHung(t, Agent);
            }

            return;
        }

        var state = files.State();
        if (JsonRead.Truthy(state["accepted"]))
        {
            AfterWork(t, run);
        }
        else if (st is null)
        {
            Lost(t, Agent, TaskStates.AgentWorking, Lang.L("сессия пропала", "session gone"), Lang.L("сессия агента пропала", "the session of the agent is gone"));
        }
        else if (st is "failed" or "stopped")
        {
            if (!CheckLimit(e, t))
            {
                Lost(t, Agent, TaskStates.AgentWorking, Lang.L($"сессия {st}", $"session {st}"), Lang.L("сессия агента остановилась", "the session of the agent stopped"));
            }
        }
        else if (!Fresh(e) && !StoppedByLimit(t, Agent, e) && !(st == "blocked" && TimeIsOver(t, run, e)))
        {
            if (st == "blocked" && QuestionOf(e) is null)
            {
                Blocked(t, Agent, e); // its CLI asks for a permission: only the user can give it
            }
            else if (HasServer(t, state, e))
            {
                NothingAccepted(t, files, run, state, asks: st == "blocked");
            }
        }
    }

    // the turn runs, or waits for an answer, longer than the plugin allows; an accepted result stays for Retry
    private bool TimeIsOver(JsonObject t, AgentRun run, JsonObject e)
    {
        if (run.TimeoutMinutes <= 0 || AgeMinutes(JsonRead.Or(e["resumed_at"], e["started_at"])) <= run.TimeoutMinutes)
        {
            return false;
        }

        StopSession(e);
        ToHuman(t, Lang.L($"агент работал дольше {run.TimeoutMinutes} мин", $"the agent worked longer than {run.TimeoutMinutes} min"), "agent_timeout");
        return true;
    }

    // The turn ended, and the MCP server of the run has never told that it started. Its word can still be on the way.
    private bool HasServer(JsonObject t, JsonObject state, JsonObject e)
    {
        var run = RunOf(t);
        if (JsonRead.Truthy(state["server_at"]))
        {
            run.Remove("no_server_at");
            return true;
        }

        if (!JsonRead.Truthy(run["no_server_at"]))
        {
            run["no_server_at"] = Iso();
        }
        else if (AgeMinutes(run["no_server_at"]) >= ServerWait)
        {
            StopSession(e); // the next turn starts a new process, with new servers
            ToHuman(t, Lang.L("инструменты Takt в сессии агента не запустились", "the Takt tools in the session of the agent did not start"), "agent_server");
        }

        return false;
    }

    // rules 4 to 6: the attempts are used up, a new failure, or the turn gave nothing (also a question)
    private void NothingAccepted(JsonObject t, AgentRunFiles files, AgentRun run, JsonObject state, bool asks)
    {
        var failed = (state["failed"] as JsonArray)?.Count ?? 0;
        var last = LastReason(state);
        var marks = RunOf(t);
        if (failed >= run.Attempts || failed > Count(marks, "failed_seen"))
        {
            NextAttempt(t, run, failed, last);
            return;
        }

        if (HeldWake(t, Agent))
        {
            return; // before the failure is written: the next pass does this step again
        }

        var text = asks ? P.AgentNoAnswer() : P.AgentReminder();
        if (!JsonRead.Truthy(marks["reminded"]))
        {
            marks["reminded"] = true;
        }
        else
        {
            var why = asks ? Lang.L("агент снова задал вопрос вместо результата", "the agent asked again instead of giving the result")
                : Lang.L("агент снова закончил ход без результата", "the agent ended its turn again without a result");
            files.Change(s =>
            {
                ((JsonArray)s["failed"]!).Add(new JsonObject { ["at"] = Iso(), ["kind"] = "silent", ["reason"] = why });
                return true;
            });
            marks["failed_seen"] = ++failed;
            if (failed >= run.Attempts)
            {
                NoResult(t, why);
                return;
            }
        }

        WakeOrStop(t, text);
    }

    // a failure that the agent has not heard of: its reason, or the end of the attempts
    private void NextAttempt(JsonObject t, AgentRun run, int failed, string reason)
    {
        if (failed >= run.Attempts)
        {
            NoResult(t, reason);
        }
        else if (!HeldWake(t, Agent))
        {
            RunOf(t)["failed_seen"] = failed;
            WakeOrStop(t, P.AgentFailure(reason, run.Attempts - failed));
        }
    }

    private void NoResult(JsonObject t, string reason) =>
        ToHuman(t, Lang.L($"агент не дал результата: {reason}", $"the agent gave no result: {reason}"), "agent_result");

    private static string LastReason(JsonObject state) =>
        JsonRead.AsString(((state["failed"] as JsonArray)?.LastOrDefault() as JsonObject)?["reason"]) ?? string.Empty;

    private void WakeOrStop(JsonObject t, string text)
    {
        if (!WakeAgent(t, text))
        {
            ToHuman(t, Lang.L("сессию агента не удалось возобновить", "the session of the agent could not be resumed"), "session");
        }
    }

    // the task is at work on disk before the turn starts: its first call must not be refused
    private bool WakeAgent(JsonObject t, string text)
    {
        SetState(t, TaskStates.AgentWorking);
        t.Remove("waits");
        Store.SaveTask(t);
        if (!Wake(t, Agent, text, why: "agent"))
        {
            return false;
        }

        Touch(t, Agent);
        return true;
    }

    /// <summary>A result is accepted: the checks of it, or the end.</summary>
    private void AfterWork(JsonObject t, AgentRun run)
    {
        t.Remove("limit_stopped");
        t.Remove("waits");
        RunOf(t).Remove("no_server_at");
        if (run.After.Count > 0)
        {
            AskCheck(t, AgentCheckOutcome.After);
        }
        else
        {
            FinishAgent(t);
        }
    }

    private void FinishAgent(JsonObject t)
    {
        SetState(t, "done");
        var (id, run) = (JsonRead.Str(t["id"]), RunOf(t));
        var (plugin, agent) = (JsonRead.Str(run["plugin"]), JsonRead.Str(run["agent"]));
        Emit(t, "agent_done", Lang.L($"{id}: агент {agent} плагина {plugin} дал результат", $"{id}: the agent {agent} of the plugin {plugin} gave its result"), key: "agent_done");
    }

    /// <summary>The outcome of the asked check. After a passed check before the work <see cref="Schedule"/> starts the agent.</summary>
    private void AdvAgentChecking(JsonObject t)
    {
        var files = RunFiles(t);
        if (files.Run() is not { } run)
        {
            Damaged(t);
            return;
        }

        var check = RunOf(t)["check"] as JsonObject;
        var before = JsonRead.AsString(check?["phase"]) == AgentCheckOutcome.Before;
        switch (files.Check(Count(check, "n")))
        {
            case null:
                break;
            case { Outcome: AgentCheckOutcome.Passed }:
                if (!before)
                {
                    FinishAgent(t);
                }

                break;
            case { Outcome: AgentCheckOutcome.Refused } refused when before:
                ToHuman(t, refused.Reason, "agent_before");
                break;
            case { Outcome: AgentCheckOutcome.Refused } refused:
                NextAttempt(t, run, (files.State()["failed"] as JsonArray)?.Count ?? 0, refused.Reason);
                break;
            case { } broken:
                ToHuman(t, broken.Reason, "agent_check");
                break;
        }
    }

    private void Damaged(JsonObject t) =>
        ToHuman(t, Lang.L("файлы запуска агента повреждены", "the files of the agent run are damaged"), "agent_files");

    // "Retry" gives the session new attempts; else it only repeats a check, ends the task or starts it over
    private bool RetryWakes(JsonObject t) =>
        !StoppedBefore(t) && Cur(t, Agent) is not null && RunFiles(t) is var files && files.Run() is not null && !JsonRead.Truthy(files.State()["accepted"]);

    // the stop came before the work: a check before it
    private static bool StoppedBefore(JsonObject t) => StageBeforeHuman(t) switch
    {
        TaskStates.AgentWorking => false,
        TaskStates.AgentChecking => JsonRead.AsString((RunOf(t)["check"] as JsonObject)?["phase"]) == AgentCheckOutcome.Before,
        _ => true,
    };

    /// <summary>The user pressed "Retry" (<see cref="DoRetry"/>).</summary>
    private void RetryAgent(JsonObject t)
    {
        var reason = JsonRead.AsString(t["human_reason"]) ?? string.Empty;
        var wakes = RetryWakes(t);
        t["retry_requested"] = false;
        t["human_reason"] = null;
        foreach (var key in new[]
        {
            "human_action", "human_watch", "retry_note", "auto_resumed", "nudged", "limit_hits", "limit_stopped", "api_retries",
            TaskKeys.NetworkStopped, TaskKeys.NetworkRetries, "waits",
        })
        {
            t.Remove(key);
        }

        var files = RunFiles(t);
        if (!StoppedBefore(t) && files.Run() is { } run && JsonRead.Truthy(files.State()["accepted"]))
        {
            AfterWork(t, run);
        }
        else
        {
            if (!StoppedBefore(t))
            {
                files.StartOver();
                foreach (var key in new[] { "reminded", "failed_seen", "no_server_at" })
                {
                    RunOf(t).Remove(key);
                }
            }

            if (!wakes || !WakeAgent(t, P.AgentRetry(reason)))
            {
                SetState(t, "new", Lang.L("повтор", "retry"));
            }
        }

        var id = JsonRead.Str(t["id"]);
        Emit(t, "retry", Lang.L($"{id}: повтор — агент продолжает", $"{id}: retry — the agent goes on"), key: $"retry:{Head(Iso(), 16)}");
    }
}
