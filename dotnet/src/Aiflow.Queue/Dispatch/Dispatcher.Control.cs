using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools;
using Aiflow.Tools.Sessions;
using P = Aiflow.Queue.Prompts.Prompts;

namespace Aiflow.Queue.Dispatch;

/// <summary>
/// The control of the queue: the usage limit and API failures, the queue pauses, the commands of the panel and the
/// CLI, and the pause of one task.
/// </summary>
public partial class Dispatcher
{
    /// <summary>Minutes after an API failure before the session is woken.</summary>
    public const int ApiRetryWait = 2;

    /// <summary>
    /// Wakes after an API failure in a row for one session; a new report of the session resets the count.
    /// </summary>
    public const int ApiRetryMax = 5;

    /// <summary>Post-online restart attempts after network loss before escalating to a human.</summary>
    public const int NetworkRetryMax = 5;

    /// <summary>
    /// The CLI ended the turn with a usage-limit error, then the queue pauses. Only the error of the session counts: its
    /// messages, questions and tool lines can speak about the limits of any other service. The error of a CLI the user
    /// added can be the last lines of its output, so the same session without progress pauses the queue at most
    /// <see cref="Comments.LimitHitsMax"/> times in a row; after that it is handled as usual.
    /// </summary>
    internal bool CheckLimit(JsonObject? entry, JsonObject? t = null)
    {
        if (entry is null || entry.Count == 0)
        {
            return false;
        }

        if (!Comments.LimitRegex().IsMatch(JsonRead.AsString(Sess(entry)?["error"]) ?? string.Empty))
        {
            return false;
        }

        if ((JsonRead.Or(Q["pauses"], null) as JsonObject)?.ContainsKey("rate_limit") == true)
        {
            // the pause has begun for another session, this one is woken after it too
            if (t is not null && !JsonNode.DeepEquals((JsonRead.Or(t["limit_stopped"], null) as JsonObject)?["sid"], entry["id"]))
            {
                t["limit_stopped"] = LimitStopped(t, entry);
            }

            return true;
        }

        if (t is not null)
        {
            if (JsonNode.DeepEquals((JsonRead.Or(t["limit_stopped"], null) as JsonObject)?["sid"], entry["id"])
                && HeldWake(t, RoleOf(t, entry)))
            {
                return true; // the pause of this stop is over, and its wake is held: not a new stop
            }

            if (StoppedByLimit(t, RoleOf(t, entry), entry))
            {
                return true;
            }

            var hits = JsonRead.Or(t["limit_hits"], null) as JsonObject ?? [];
            var n = JsonNode.DeepEquals(hits["sid"], entry["id"]) ? (JsonRead.Int(hits["n"]) ?? 0) + 1 : 1;
            if (n > Comments.LimitHitsMax)
            {
                return false;
            }

            t["limit_hits"] = new JsonObject { ["sid"] = entry["id"]?.DeepClone(), ["n"] = n };
            t["limit_stopped"] = LimitStopped(t, entry);
        }

        LimitPause(null);
        return true;
    }

    private JsonObject LimitStopped(JsonObject t, JsonObject entry) =>
        new() { ["sid"] = entry["id"]?.DeepClone(), ["role"] = RoleOf(t, entry), ["at"] = Iso() };

    /// <summary>
    /// The turn of the session ended with a usage-limit error (<see cref="LimitOf"/>). Then it is not a turn without a
    /// report, not a question and not a lost session: the queue pauses until the limit resets, remembers the session
    /// and wakes it after the reset itself (<see cref="ResumeAfterLimit"/>).
    /// </summary>
    internal bool StoppedByLimit(JsonObject t, string role, JsonObject? e)
    {
        if (e is null || e.Count == 0)
        {
            return false;
        }

        var hit = LimitOf(e);
        if (hit is null)
        {
            return StoppedByNetwork(t, role, e) || StoppedByApiError(t, role, e);
        }

        t.Remove("waits"); // an earlier pass can have taken this stop for a question to the user

        if (!JsonNode.DeepEquals((JsonRead.Or(t["limit_stopped"], null) as JsonObject)?["sid"], e["id"]))
        {
            t["limit_stopped"] = new JsonObject { ["sid"] = e["id"]?.DeepClone(), ["role"] = role, ["at"] = hit.At };
            Store.Log(JsonRead.Str(t["id"]), new JsonObject { ["limit"] = Head(hit.Text, 200), ["role"] = role });
        }
        else if (HeldWake(t, role))
        {
            return true; // the pause of this stop is over, and its wake is held: not a new stop
        }

        if (hit.Reset is not { } reset || reset > Now())
        {
            LimitPause(hit.Reset);
        }

        return true;
    }

    // The holder of the session wrote what the CLI told: the cause and the time of the reset. The journal is only for a
    // session without it: a line that comes after the error (the end of a background command) hides the error there.
    private LimitHit? LimitOf(JsonObject e) => Sess(e)?["limit"] is JsonObject told
        ? new LimitHit(JsonRead.Str(told["text"]), JsonRead.Str(told["at"]), Time.ParseIso(JsonRead.AsString(told["reset"])))
        : ApiErrors.LimitError(SessionUuid(e), _clock);

    /// <summary>
    /// Whether <paramref name="error"/> is a network/transient error or an offline ACP startup error
    /// (<c>offers no choice of the model</c>). Sets <paramref name="offline"/> when the network probe reports offline.
    /// </summary>
    internal bool IsNetworkFailureText(string? error, out bool offline)
    {
        offline = false;
        if (string.IsNullOrEmpty(error))
        {
            return false;
        }

        if (ApiErrors.IsOfflineStartupErrorText(error))
        {
            if (_network.IsOnline())
            {
                return false; // genuine misconfiguration while online
            }

            offline = true;
            return true;
        }

        if (ApiErrors.IsTransientErrorText(error))
        {
            offline = !_network.IsOnline();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Parks a task in <c>network_stopped</c> while offline without pausing the queue or consuming retry budget.
    /// </summary>
    internal void ParkForNetwork(JsonObject t, string role, string? sid, string error)
    {
        t.Remove("waits");
        var existing = JsonRead.Or(t[TaskKeys.NetworkStopped], null) as JsonObject;
        var sidStr = sid ?? string.Empty;
        if (existing is null || JsonRead.AsString(existing["sid"]) != sidStr || JsonRead.AsString(existing["role"]) != role)
        {
            t[TaskKeys.NetworkStopped] = new JsonObject
            {
                ["sid"] = sidStr,
                ["role"] = role,
                ["at"] = Iso(),
                ["error"] = HumanCodes.ShortReason(error, 200),
            };
            Store.Log(JsonRead.Str(t["id"]), new JsonObject { ["network_stopped"] = Head(error, 200), ["role"] = role });
        }
    }

    /// <summary>
    /// The session failed with a network/transient error or offline ACP startup error while offline: park it in
    /// <c>network_stopped</c> until connectivity returns, without pausing the queue or burning retry attempts.
    /// </summary>
    internal bool StoppedByNetwork(JsonObject t, string role, JsonObject? e)
    {
        if (JsonRead.Or(t[TaskKeys.NetworkStopped], null) is JsonObject parked && parked.Count > 0)
        {
            return true; // already parked in this pass (ResumeAfterNetwork left it because still offline)
        }

        var sid = JsonRead.Str(e?["id"]);
        var err = JsonRead.AsString(Sess(e)?["error"]);
        if (IsNetworkFailureText(err, out var offline) && offline)
        {
            ParkForNetwork(t, role, sid, err!);
            return true;
        }

        if (e is not null && ApiErrors.TransientApiError(SessionUuid(e), _clock) is { } hit && !_network.IsOnline())
        {
            ParkForNetwork(t, role, sid, JsonRead.Str(hit["text"]));
            return true;
        }

        return false;
    }

    /// <summary>
    /// The turn ended with an API connection failure (no response, 5xx, overload) — either in a Claude transcript or in
    /// a hosted session's <c>error</c> field. It is not a question to a human: after <see cref="ApiRetryWait"/> minutes
    /// the queue wakes the session itself. At most <see cref="ApiRetryMax"/> times in a row; then to a human as usual.
    /// </summary>
    internal bool StoppedByApiError(JsonObject t, string role, JsonObject e)
    {
        var hit = ApiErrors.TransientApiError(SessionUuid(e), _clock);
        if (hit is null && JsonRead.AsString(Sess(e)?["error"]) is { Length: > 0 } err && ApiErrors.IsTransientErrorText(err))
        {
            var at = JsonRead.Or(Sess(e)?["updatedAt"],
                JsonRead.Or(Sess(e)?["turnAt"],
                    JsonRead.Or(Sess(e)?["startedAt"],
                        JsonRead.Or(e["resumed_at"], JsonRead.Or(e["started_at"], JsonValue.Create(Iso()))))));
            hit = new JsonObject { ["text"] = err, ["at"] = at?.DeepClone() };
        }

        if (hit is null)
        {
            return false;
        }

        var tries = SetDefaultObject(t, "api_retries");
        var eid = JsonRead.Str(e["id"]);
        var mine = JsonRead.Or(tries[eid], null) as JsonObject ?? [];
        if (JsonNode.DeepEquals(mine["error_at"], hit["at"]))
        {
            return true; // this error is handled already: the session was woken, its new turn is awaited
        }

        var n = Count(mine, "n");
        if (n >= ApiRetryMax)
        {
            return false;
        }

        if (AgeMinutes(hit["at"]) < ApiRetryWait)
        {
            return true; // wait: the connection may not be back yet
        }

        if (HeldWake(t, role) || (role == "worker" && !Withdraw(t, keepRecord: true)))
        {
            return true; // the next pass wakes it
        }

        tries[eid] = new JsonObject { ["n"] = n + 1, ["error_at"] = hit["at"]?.DeepClone() };
        var text = JsonRead.Str(hit["text"]);
        Store.Log(JsonRead.Str(t["id"]), new JsonObject { ["api_error"] = Head(text, 200), ["role"] = role });
        var state = JsonRead.AsString(t["state"]) ?? "in_progress";
        if (TryResume(t, role, state, Lang.L("сбой связи с API: " + HumanCodes.ShortReason(text, 120),
                "API connection failure: " + HumanCodes.ShortReason(text, 120)), auto: false))
        {
            t.Remove("waits");
            Touch(t, role);
            SeenAwake(Cur(t, role));
            return true;
        }

        return false;
    }

    /// <summary>
    /// Connectivity returned: wake or re-launch every task parked in <c>network_stopped</c> (skipping held/terminal
    /// tasks). Does not probe the network when no task is parked.
    /// </summary>
    internal void ResumeAfterNetwork(List<JsonObject> tasks)
    {
        if (!tasks.Any(t => JsonRead.Or(t[TaskKeys.NetworkStopped], null) is JsonObject { Count: > 0 } && !JsonRead.Truthy(t["hold"])))
        {
            return;
        }

        if (!_network.IsOnline())
        {
            return;
        }

        foreach (var t in tasks)
        {
            if (JsonRead.Or(t[TaskKeys.NetworkStopped], null) is not JsonObject ns || ns.Count == 0 || JsonRead.Truthy(t["hold"]))
            {
                continue;
            }

            var role = JsonRead.AsString(JsonRead.Or(ns["role"], null)) ?? "worker";
            var sid = JsonRead.AsString(ns["sid"]) ?? string.Empty;
            var state = JsonRead.AsString(t["state"]) ?? "in_progress";
            var e = Cur(t, role);
            if (TaskStates.Terminal.Contains(state)
                || (e is not null && sid.Length > 0 && !JsonNode.DeepEquals(e["id"], ns["sid"]))
                || (e is not null && SState(e) == "working")
                || (role == "worker" && TaskApproval.Of(t).Reviewed)
                || (role == Agent && sid.Length > 0 && state != TaskStates.AgentWorking))
            {
                t.Remove(TaskKeys.NetworkStopped);
                Store.SaveTask(t);
                continue;
            }

            if (HeldWake(t, role) || (role == "worker" && !Withdraw(t, keepRecord: true)))
            {
                Store.SaveTask(t);
                continue;
            }

            t.Remove(TaskKeys.NetworkStopped);
            var retries = SetDefaultObject(t, TaskKeys.NetworkRetries);
            var key = sid.Length > 0 ? sid : role;
            var mine = JsonRead.Or(retries[key], null) as JsonObject ?? [];
            var n = Count(mine, "n");
            if (n >= NetworkRetryMax)
            {
                ToHuman(t, Lang.L("сеть восстановилась, но сессия продолжает падать после нескольких перезапусков",
                    "the network returned, but the session keeps failing after repeated restarts"), "session");
                Store.SaveTask(t);
                continue;
            }

            retries[key] = new JsonObject { ["n"] = n + 1, ["at"] = Iso() };
            if (sid.Length > 0 && e is not null
                && TryResume(t, role, state, Lang.L("сеть восстановилась", "network connection restored"), auto: false))
            {
                t.Remove("waits");
                Touch(t, role);
                SeenAwake(Cur(t, role));
            }
            else if (sid.Length == 0 && state is "new" or "approved" or "ready" or TaskStates.AgentChecking)
            {
                // Schedule() / ScheduleReviews() in this same pass will launch the session now that network_stopped is cleared
            }
            else if (sid.Length == 0 && state == "in_review"
                && WakeForReview(t, P.ResumePrompt(t, state, Lang.L("сеть восстановилась", "network connection restored"), BaseBranch), "review"))
            {
                Touch(t, role);
                SeenAwake(Cur(t, role));
            }
            else
            {
                ToHuman(t, Lang.L("сеть восстановилась, но сессию не удалось возобновить",
                    "the network returned, but the session could not be resumed"), "session");
            }

            Store.SaveTask(t);
        }
    }

    /// <summary>
    /// Detects a hosted session stuck in <c>working</c> past <c>session_startup_timeout_minutes</c> with zero output
    /// events in the current turn (either <c>turnAt</c> is still null, or both <c>turnAt</c> and event-log mtime exceed
    /// the timeout and <see cref="HostedSessions.TurnHasOutput"/> is false). Stops the session and parks it in
    /// <c>network_stopped</c> (if offline) or retries up to <see cref="ApiRetryMax"/> / escalates to <c>stall</c> (if
    /// online).
    /// </summary>
    internal bool StartupHung(JsonObject t, string role)
    {
        var limit = Cfg.ContainsKey("session_startup_timeout_minutes") ? Number(Cfg["session_startup_timeout_minutes"]) : 5;
        var e = Cur(t, role);
        if (limit <= 0 || e is null || Fresh(e))
        {
            return false;
        }

        var sid = JsonRead.Str(e["id"]);
        if (HostedSessions.ToolOf(sid) is null)
        {
            return false;
        }

        var live = Sess(e);
        if (live is null || JsonRead.AsString(live["state"]) != "working")
        {
            return false;
        }

        if (!JsonRead.Truthy(live["startedAt"]) && !JsonRead.Truthy(live["turnAt"]))
        {
            return false; // not a hosted session entry with startup/turn timestamps
        }

        if (!JsonRead.Truthy(live["turnAt"]))
        {
            if (AgeMinutes(live["startedAt"]) < limit)
            {
                return false;
            }
        }
        else
        {
            if (AgeMinutes(live["turnAt"]) < limit)
            {
                return false;
            }

            if (Transcripts.AgeMinutes(sid, _clock) is { } logAge && logAge < limit)
            {
                return false;
            }

            if (HostedSessions.TurnHasOutput(sid))
            {
                return false;
            }
        }

        Clis.Of(sid).Stop(sid);
        live["state"] = "stopped";
        live.Remove("pid");
        var mins = IntText(limit);

        if (!_network.IsOnline())
        {
            ParkForNetwork(t, role, sid, Lang.L($"сессия не ответила за {mins} мин (нет сети)",
                $"session produced no output for {mins} min (offline)"));
            return true;
        }

        var tries = SetDefaultObject(t, "api_retries");
        var mine = JsonRead.Or(tries[sid], null) as JsonObject ?? [];
        var n = Count(mine, "n");
        if (n >= ApiRetryMax)
        {
            ToHuman(t, Lang.L($"{role} не отвечает при старте уже {mins} мин (после {n} попыток)",
                $"{role} produced no output at startup for {mins} min (after {n} attempts)"), "stall");
            return true;
        }

        if (HeldWake(t, role) || (role == "worker" && !Withdraw(t, keepRecord: true)))
        {
            return true;
        }

        tries[sid] = new JsonObject { ["n"] = n + 1, ["error_at"] = Iso() };
        Store.Log(JsonRead.Str(t["id"]), new JsonObject { ["startup_hung"] = mins, ["role"] = role });
        var state = JsonRead.AsString(t["state"]) ?? "in_progress";
        if (TryResume(t, role, state, Lang.L($"сессия зависла при старте ({mins} мин без ответа)",
                $"session hung at startup ({mins} min with no output)"), auto: false))
        {
            t.Remove("waits");
            Touch(t, role);
            SeenAwake(Cur(t, role));
        }
        else
        {
            ToHuman(t, Lang.L($"{role} завис при старте ({mins} мин без ответа), но перезапустить сессию не удалось",
                $"{role} hung at startup ({mins} min with no output), and the session could not be restarted"), "stall");
        }

        return true;
    }

    /// <summary>
    /// The queue pauses until the limit resets (and two minutes more); an unknown reset time is
    /// <c>rate_limit_pause_minutes</c>. A new stop with a later reset extends the pause.
    /// </summary>
    internal void LimitPause(DateTimeOffset? reset)
    {
        DateTimeOffset until;
        string text;
        if (reset is { } r)
        {
            until = r + TimeSpan.FromMinutes(2);
            var local = TimeZoneInfo.ConvertTime(until, TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture);
            text = Lang.L($"лимит использования: очередь на паузе до {local}, потом остановленные сессии продолжат",
                $"usage limit: queue paused until {local}, then the stopped sessions continue");
        }
        else
        {
            var mins = Float(Cfg["rate_limit_pause_minutes"]) is { } m && m != 0 ? m : 30;
            until = Now() + TimeSpan.FromMinutes(mins);
            var g = mins.ToString("G", CultureInfo.InvariantCulture);
            text = Lang.L($"лимит использования: очередь на паузе на {g} мин, потом остановленные сессии продолжат",
                $"usage limit: queue paused for {g} min, then the stopped sessions continue");
        }

        var pauses = SetDefaultObject(Q, "pauses");
        if (!pauses.ContainsKey("rate_limit"))
        {
            Pause("rate_limit", null, text);
            pauses["rate_limit"]!["until"] = Time.Iso(until);
        }
        else if (pauses["rate_limit"] is JsonObject cur && JsonRead.Truthy(cur["until"])
                 && (Time.ParseIso(JsonRead.AsString(cur["until"])) ?? Now()) < until)
        {
            cur["until"] = Time.Iso(until); // another project or session learnt a later reset
        }
    }

    /// <summary>
    /// The limit pause is gone (the time passed or "Resume queue"): wake every session that stopped on it.
    /// </summary>
    internal void ResumeAfterLimit(List<JsonObject> tasks)
    {
        if ((JsonRead.Or(Q["pauses"], null) as JsonObject)?.ContainsKey("rate_limit") == true)
        {
            return;
        }

        foreach (var t in tasks)
        {
            if (JsonRead.Or(t["limit_stopped"], null) is not JsonObject ls || ls.Count == 0 || JsonRead.Truthy(t["hold"]))
            {
                continue; // a held task: its session is woken after "Resume"
            }

            var role = JsonRead.AsString(JsonRead.Or(ls["role"], null)) ?? "worker";
            var e = Cur(t, role);
            if (TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty) || e is null || e.Count == 0
                || !JsonNode.DeepEquals(e["id"], ls["sid"]) || SState(e) == "working"
                || (role == "worker" && TaskApproval.Of(t).Reviewed)
                || (role == Agent && JsonRead.AsString(t["state"]) != TaskStates.AgentWorking))
            {
                // the task moved on, the session is awake already, or its PR is approved and only waits for the merge;
                // a stopped agent goes on only with "Retry"
                t.Remove("limit_stopped");
                Store.SaveTask(t);
                continue;
            }

            if (HeldWake(t, role) || (role == "worker" && !Withdraw(t, keepRecord: true)))
            {
                Store.SaveTask(t);
                continue; // the next pass wakes it
            }

            t.Remove("limit_stopped");

            // limit_hits stay: if the "limit" was other words in the error, the session stops with them again, and
            // after LimitHitsMax times it is no longer a limit (only a new report resets them)
            var state = JsonRead.AsString(t["state"]) ?? "in_progress";
            if (TryResume(t, role, state, Lang.L("лимит использования восстановился", "the usage limit was reset"),
                    auto: false))
            {
                Touch(t, role);
                SeenAwake(Cur(t, role));
            }
            else
            {
                ToHuman(t, Lang.L("после сброса лимита использования сессию не удалось возобновить",
                    "the usage limit was reset, but the session could not be resumed"), "session");
            }

            Store.SaveTask(t);
        }
    }

    // the task goes through its stage in the same pass, and the session map was read before the wake: with the old state
    // in it the stop on the limit looks like a question to the user, or like a new stop
    private void SeenAwake(JsonObject? e)
    {
        if (Sess(e) is { } seen)
        {
            seen["state"] = "working";
            seen.Remove("error");
            seen.Remove("limit");
            seen.Remove("waitingFor");
            seen.Remove("question");
        }
    }

    /// <summary>The pauses whose time is over are lifted.</summary>
    internal void CheckPauseTimer()
    {
        var now = Now();
        var due = (JsonRead.Or(Q["pauses"], null) as JsonObject ?? [])
            .Where(p => JsonRead.Truthy(p.Value?["until"]) && now >= (Time.ParseIso(JsonRead.AsString(p.Value!["until"])) ?? now))
            .Select(p => p.Key)
            .ToList();
        if (due.Count > 0)
        {
            Unpause(due, Lang.L("пауза по лимиту закончилась, очередь продолжает",
                "the limit pause is over, the queue continues"));
        }
    }

    /// <summary>
    /// The pause of one task (the "Pause" button, <c>aiflow hold</c>): the queue does not start or wake its sessions
    /// and does not handle its reports and review; the running turn finishes. <c>aiflow unhold</c> goes on from the
    /// same place.
    /// </summary>
    internal void Hold(JsonObject t, bool on, string reason = "")
    {
        if (TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty))
        {
            return;
        }

        var id = JsonRead.Str(t["id"]);
        if (on && !JsonRead.Truthy(t["hold"]))
        {
            var hold = new JsonObject { ["at"] = Iso() };
            if (reason.Length > 0)
            {
                hold["reason"] = reason;
            }

            if (JsonRead.Truthy(t["pr"]) && JsonRead.AsString(t["pr_state"]) is not ("draft" or "merged" or "closed"))
            {
                hold[HoldAutoMergeOn] = true;
            }

            t["hold"] = hold;
            Emit(t, "held", Lang.L($"{id}: задача на паузе", $"{id}: task paused") + (reason.Length > 0 ? $" — {reason}" : ""));
            Store.SaveTask(t); // aiflow review sees the pause at once, before the slow gh call
            HoldAutoMerge(t);
        }
        else if (!on && t.Remove("hold", out var was) && JsonRead.Truthy(was))
        {
            Emit(t, "unheld", Lang.L($"{id}: задача продолжает", $"{id}: task resumed"));
        }

        Store.SaveTask(t);
    }

    /// <summary>
    /// Turns automatic approval of one task on or off (the panel, <c>aiflow auto-approve</c>). A plan that already waits is
    /// approved by the step of the task in this pass. A stop for protected paths is the only one that ends here: every
    /// other stop needs the user. What was approved and allowed before stays when it is turned off. <paramref name="plugin"/>:
    /// a plugin did it in place of the user.
    /// </summary>
    internal void AutoApprove(JsonObject t, bool on, string by, Actor? plugin = null)
    {
        if (TaskStates.IsAutoApproved(t) != on)
        {
            var id = JsonRead.Str(t["id"]);
            var why = TaskStates.WhyNoAutoApprove(t);
            if (plugin is not null && why is not null)
            {
                plugin.Refused(Store, id, "не изменил автоодобрение", "did not change automatic approval", why);
                return;
            }

            if (!on)
            {
                t.Remove(TaskKeys.AutoApprove);
                if (plugin is null)
                {
                    Store.Event("config", id, Lang.L($"{id}: автоодобрение выключено", $"{id}: automatic approval is off"));
                }
                else
                {
                    plugin.Record(Store, t, "выключил автоодобрение", "turned off automatic approval", _clock);
                }
            }
            else if (why is null)
            {
                var flag = new JsonObject { ["at"] = Iso(), ["by"] = by };
                t[TaskKeys.AutoApprove] = plugin?.Sign(flag) ?? flag;
                if (!JsonRead.Truthy(t["goal"]))
                {
                    // the planner gets all its attempts to decide the open questions
                    t.Remove("goal_question_wakes");
                    t.Remove("goal_questions_left");
                }

                if (plugin is null)
                {
                    Store.Event("config", id, Lang.L($"{id}: автоодобрение включено", $"{id}: automatic approval is on"));
                }
                else
                {
                    plugin.Record(Store, t, "включил автоодобрение", "turned on automatic approval", _clock);
                }
            }
            else
            {
                return; // the task ended or became a session while the command waited
            }
        }

        if (on && JsonRead.AsString(t["state"]) == "needs_human" && !JsonRead.Truthy(t["retry_requested"]) && StopCode(t) == "paths"
            && GrantAsked(t) is { Added.Count: > 0, Refused.Count: 0 })
        {
            t["goal_stop"] = NewStop("paths", "queue");
            t["retry_requested"] = true;
        }

        Store.SaveTask(t);
    }

    /// <summary>The key of <c>hold</c>: the auto-merge of the PR is not turned off yet; each pass tries it while the task is held.</summary>
    private const string HoldAutoMergeOn = "auto_merge_on";

    // auto-merge enabled before would merge the PR on GitHub while the task is held
    private void HoldAutoMerge(JsonObject t)
    {
        if (t["hold"] is JsonObject hold && JsonRead.Truthy(hold[HoldAutoMergeOn]) && AutoMergeOff(t))
        {
            hold.Remove(HoldAutoMergeOn);
        }
    }

    /// <summary>The key of <c>queue.json</c>: the <c>cid</c> of the last command whose result is saved.</summary>
    private const string LastCommandKey = "last_command";

    /// <summary>
    /// The commands of the panel and the CLI (<c>commands.jsonl</c>). A command stays on disk until its result is: the
    /// queue is saved after each one, then the command is confirmed, so a pass that fails or stops later loses nothing.
    /// A stop between the two repeats only this command, and its <c>cid</c> in the queue tells that it is done. A
    /// command that throws is reported and not repeated; the ones after it still run.
    /// </summary>
    internal HashSet<string> ProcessCommands(Dictionary<string, JsonObject> byId)
    {
        var touched = new HashSet<string>(StringComparer.Ordinal);
        while (Store.TakeCommands() is { Count: > 0 } batch)
        {
            foreach (var c in batch.OfType<JsonObject>())
            {
                var cid = JsonRead.AsString(c["cid"]);
                if (string.IsNullOrEmpty(cid) || JsonRead.AsString(Q[LastCommandKey]) != cid)
                {
                    var id = JsonRead.AsString(c["id"]);
                    var t = id is not null ? byId.GetValueOrDefault(id) : null;
                    if (!string.IsNullOrEmpty(id))
                    {
                        touched.Add(id);
                    }

                    try
                    {
                        ApplyCommand(c, t, byId);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        CommandFailed(c, t, e);
                    }

                    if (!string.IsNullOrEmpty(cid))
                    {
                        Q[LastCommandKey] = cid;
                    }

                    Store.SaveQueue(Q);
                }

                if (!Store.ConfirmCommand(c))
                {
                    return touched; // the command is still in the file: the next pass removes it and applies the rest
                }
            }
        }

        return touched;
    }

    // one command of the panel or the CLI; t: its task, null when the command has none or the task is gone
    private void ApplyCommand(JsonObject c, JsonObject? t, Dictionary<string, JsonObject> byId)
    {
        var kind = JsonRead.AsString(c["cmd"]);
        switch (kind)
        {
            case "pause":
                Pause("manual", null, Lang.L("очередь поставлена на паузу вручную", "queue paused manually"),
                    note: JsonRead.AsString(c["reason"]) ?? string.Empty);
                break;
            case "resume":
                Resume();
                break;
            case "limit_pause" when Time.ParseIso(JsonRead.AsString(c["until"])) is { } until:
                // the service saw the Claude limit used up: the queue waits for its reset
                LimitPause(until);
                break;
            case "accept_red":
                AcceptRed();
                break;
            case "fix_base":
                WantBaseFix();
                break;
            case "workflow_started":
                // the service started a workflow: this pass and the next ones look for its run (CheckBaseCi)
                Q["workflow_started_at"] = Iso();
                break;
            case "amend" when t is not null:
                Amend(t, c);
                break;
            case "retry" when t is not null && Actor.Of(c) is { } plugin:
                RetryByPlugin(t, c, plugin);
                break;
            case "retry" when t is not null:
                // from the button of a notification: only for the stop that it told about
                if (JsonRead.AsString(c["stop_at"]) is not { } stopAt || NotifiedVersion.SameStop(t, stopAt))
                {
                    RetryByPerson(t);
                    Store.SaveTask(t);
                }

                break;
            case "hold" or "unhold" when t is not null:
                Hold(t, kind == "hold", JsonRead.AsString(JsonRead.Or(c["reason"], null)) ?? string.Empty);
                break;
            case "auto_approve" when t is not null:
                AutoApprove(t, JsonRead.Truthy(c["on"]), JsonRead.AsString(c["by"]) ?? "cli", Actor.Of(c));
                break;
            case "approve" when t is not null && Actor.Of(c) is { } plugin:
                try
                {
                    TaskControl.ApproveByPlugin(Store, t, Gh, JsonRead.AsString(c["plan_at"]) ?? string.Empty, plugin, _clock);
                }
                catch (AiflowError e)
                {
                    plugin.Refused(Store, JsonRead.Str(t["id"]), "не одобрил план", "did not approve the plan", e.Message);
                }

                break;
            case "approve" when t is not null:
                // the approval by the button of a notification waits for the pass, so that it can be taken back
                try
                {
                    if (JsonRead.AsString(c["plan_at"]) is { } planAt)
                    {
                        NotifiedVersion.RequirePlan(Store, t, planAt);
                    }

                    PlanApproval.ApprovePlan(Store, JsonRead.Str(t["id"]), Gh);
                }
                catch (AiflowError e)
                {
                    var id = JsonRead.Str(t["id"]);
                    Emit(t, "error", Lang.L($"{id}: план не одобрен — {e.Message}",
                        $"{id}: the plan is not approved: {e.Message}"));
                }

                break;
            case "allow_paths" when t is not null:
                AllowPaths(t, c);
                break;
            case "rerun_script" when t is not null:
                // the rerun of the step scripts from the panel: the conditions are checked again under the pass lock
                var cmds = (JsonRead.Or(Cfg["after_merge"], null) as JsonArray ?? [])
                    .Select(x => JsonRead.Str(x)).Where(x => x.Trim().Length > 0).ToList();
                var (why, am) = AfterMerge.AfterMergeRerun(t, cmds, c["index"], _clock);
                if (why.Length == 0)
                {
                    t["after_merge"] = am;
                    Store.SaveTask(t);
                }

                break;
            case "paths_allowed" when t is not null:
                PathsAllowed(t, [.. (JsonRead.Or(c["paths"], null) as JsonArray ?? []).Select(x => JsonRead.Str(x))]);
                break;
            case "goal_rounds" when t is not null:
                GoalRounds(t, c);
                break;
            case "cancel" when t is not null:
                CancelQueued(t, c, byId);
                break;
        }
    }

    // A command that threw: the user sees which one and why, and its task goes back to its state on disk. A failure to
    // write that goes up: the pass fails and the command stays for the next one.
    private void CommandFailed(JsonObject c, JsonObject? t, Exception e)
    {
        var kind = JsonRead.Str(JsonRead.Or(c["cmd"], "?"));
        var why = Head(e is AiflowError ? e.Message : $"{e.GetType().Name}: {e.Message}", 300);
        var prefix = string.Empty;
        if (t is not null)
        {
            RestoreTask(t);
            prefix = $"{JsonRead.Str(t["id"])}: ";
            Store.Log(JsonRead.Str(t["id"]), new JsonObject { ["command_failed"] = kind, ["traceback"] = Tail(e.ToString(), 4000) });
        }

        Emit(t, "error", Lang.L($"{prefix}команда «{kind}» не выполнена — {why}", $"{prefix}the command \"{kind}\" failed: {why}"));
    }

    // The command already changed the task, and the pass stopped before it saved the queue. The mark is written together
    // with the effect of the command (MarkCommand).
    private static bool CommandApplied(JsonObject t, JsonObject c) =>
        JsonRead.AsString(c["cid"]) is { Length: > 0 } cid && JsonRead.AsString(t[TaskKeys.LastCommand]) == cid;

    private static void MarkCommand(JsonObject t, JsonObject c)
    {
        if (JsonRead.AsString(c["cid"]) is { Length: > 0 } cid)
        {
            t[TaskKeys.LastCommand] = cid;
        }
    }

    /// <summary>
    /// <c>cancel</c> from the panel while a pass held the lock: applied here, on the pass's own task objects, so that the
    /// rest of the pass keeps the cancelled state. A failure (a dependent the person did not confirm, a session that is
    /// starting) is an event; the other commands still run.
    /// </summary>
    private void CancelQueued(JsonObject t, JsonObject c, Dictionary<string, JsonObject> byId)
    {
        var id = JsonRead.Str(t["id"]);
        if (TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty))
        {
            return;
        }

        var confirmed = (JsonRead.Or(c["confirmed"], null) as JsonArray ?? []).Select(x => JsonRead.Str(x)).ToList();
        try
        {
            var r = TaskControl.CancelHeld(Store, byId, Q, [id], () => Clis, () => Gh,
                JsonRead.AsString(JsonRead.Or(c["note"], null)) ?? "takt cancel", _clock, JsonRead.Truthy(c["with_dependents"]), confirmed);
            if (r.Warnings.Count > 0)
            {
                Emit(t, "error", Lang.L($"{id}: снята, но: ", $"{id}: cancelled, but: ") + string.Join("; ", r.Warnings));
            }
        }
        catch (Exception e) when (e is AiflowError or IOException or UnauthorizedAccessException)
        {
            Emit(t, "error", Lang.L($"{id}: не снята — {e.Message}", $"{id}: not cancelled: {e.Message}"));
        }
    }

    /// <summary>
    /// <c>goal_rounds</c> from the panel: <c>n</c> of the command more rounds for a goal. A goal whose rounds ran out goes
    /// on as by "Retry"; the rounds given here are enough, so the retry does not add its own.
    /// </summary>
    private void GoalRounds(JsonObject t, JsonObject c)
    {
        var id = JsonRead.Str(t["id"]);
        var n = JsonRead.Int(c["n"]) ?? 0;
        if (JsonRead.AsString(t["kind"]) != "goal" || n < 1 || TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty)
            || CommandApplied(t, c))
        {
            return;
        }

        var resume = Goals.OutOfRounds(t);
        t["goal_extra_rounds"] = (JsonRead.Int(JsonRead.Or(t["goal_extra_rounds"], 0)) ?? 0) + n;
        if (resume)
        {
            t["retry_requested"] = true;
        }

        MarkCommand(t, c);
        Store.SaveTask(t);
        Emit(t, "goal_rounds_added", Lang.L($"{id}: ещё кругов: {n}", $"{id}: {n} more rounds"));
    }

    private void Resume()
    {
        // the pauses "no base branch" and "red branch" are lifted only by their condition
        var pauses = JsonRead.Or(Q["pauses"], null) as JsonObject;
        var queued = TaskStates.QueuePauses(pauses);
        var kept = TaskStates.KeptPauses(pauses).Where(queued.Contains).ToList();
        if (kept.Count > 0 && !(pauses ?? []).Any(p => TaskStates.ManualPauses.Contains(p.Key)))
        {
            // nothing to lift, and the queue stands: a "resume" swallowed silently looks like a failure
            Emit(null, "pause_kept", Lang.L("«Продолжить очередь» эту паузу не снимает: ",
                "\"Resume queue\" does not lift this pause: ") + TaskStates.KeptPauseText(kept));
        }

        Unpause(TaskStates.ManualPauses, Lang.L("очередь возобновлена", "queue resumed"));
        if (_gate.Held.Count > 0)
        {
            var names = string.Join(", ", _gate.Held.Select(Subscriptions.Name));
            Emit(null, "pause_kept", Lang.L($"шаги на подписке ждут вашего разрешения по лимиту: {names}. Кнопка «Разрешить работу» — в панели",
                $"the steps on a subscription wait for your permission at its limit: {names}. The button \"Allow the work\" is in the panel"));
        }
    }

    private void Amend(JsonObject t, JsonObject c)
    {
        var id = JsonRead.Str(t["id"]);
        if (TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty))
        {
            Emit(t, "error", Lang.L($"{id}: задача уже завершена — дополнение не принято, поставьте новую задачу",
                $"{id}: the task is already finished — the addition was not accepted; add a new task"));
            return;
        }

        if (NotTaken(t))
        {
            return;
        }

        var text = JsonRead.AsString(JsonRead.Or(c["text"], null)) ?? string.Empty;
        if (text.Trim().Length == 0 || CommandApplied(t, c))
        {
            return;
        }

        var source = JsonRead.AsString(JsonRead.Or(c["source"], null)) ?? "cli";
        var item = AddAmendment(t, text, source, author: JsonRead.AsString(c["author"]));
        MarkCommand(t, c);
        Store.SaveTask(t); // before the slow gh call: a stop during it must not add the amendment again

        try
        {
            if (JsonRead.AsString(item["source"]) is "cli" or "panel")
            {
                PostAmendment(t, item); // external events keep their history in their source
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // the amendment is accepted already: only its comment is missing in the PR
            Store.Log(id, new JsonObject { ["amend_comment_failed"] = Head(e.Message, 300) });
        }

        Store.SaveTask(t);
    }

    // a run of a plugin agent does not take the command: the user hears why
    private bool NotTaken(JsonObject t)
    {
        if (TaskStates.WhyNotForAgent(t) is not { } why)
        {
            return false;
        }

        Emit(t, "error", $"{JsonRead.Str(t["id"])}: {why}");
        return true;
    }

    private void AllowPaths(JsonObject t, JsonObject c)
    {
        // the permission from the panel while a pass ran: applied here, under the pass lock
        var paths = (JsonRead.Or(c["paths"], null) as JsonArray ?? [])
            .Select(x => JsonRead.Str(x)).Where(x => x.Trim().Length > 0).ToList();
        if (TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty) || paths.Count == 0 || NotTaken(t))
        {
            return;
        }

        if (Actor.Of(c) is { } plugin)
        {
            AllowPathsByPlugin(t, c, paths, plugin);
        }
        else if (ProtectedPaths.ApplyAllowedPaths(Store, t, paths, _clock))
        {
            RetryByPerson(t);
            Store.SaveTask(t);
        }
        else
        {
            PathsAllowed(t, paths);
        }
    }

    // the permission of a plugin while a pass ran: only what the task still asks for; the task goes on from the stop that the
    // plugin saw, when it stopped for its paths and has all of them
    private void AllowPathsByPlugin(JsonObject t, JsonObject c, List<string> paths, Actor plugin)
    {
        List<string> added;
        try
        {
            added = ProtectedPaths.ApplyPluginPaths(Store, t, ProtectedPaths.CleanPaths(paths), Cfg, plugin, _clock);
        }
        catch (AiflowError e)
        {
            plugin.Refused(Store, JsonRead.Str(t["id"]), "не разрешил защищённые пути", "did not allow protected paths", e.Message);
            return;
        }

        if (added.Count == 0)
        {
            return;
        }

        if (JsonRead.AsString(t["state"]) != "needs_human")
        {
            PathsAllowed(t, added);
        }
        else if (JsonRead.AsString(c["stop_at"]) is { } stopAt && NotifiedVersion.SameStop(t, stopAt) && TaskControl.HasItsPaths(Store, t, Cfg))
        {
            GoOnWithPaths(t);
        }
    }

    // the stop is over with its paths; the counters of the user's retry stay
    private void GoOnWithPaths(JsonObject t)
    {
        t.Remove(TaskKeys.GoalStop);
        t[TaskKeys.RetryRequested] = true;
        Store.SaveTask(t);
    }

    /// <summary>
    /// <c>retry</c> of a plugin, for the stop that it saw: after its permission for the paths, or on the way to the merge. All
    /// checks of the call are done again; a refusal is a line of the journal.
    /// </summary>
    private void RetryByPlugin(JsonObject t, JsonObject c, Actor plugin)
    {
        if (CommandApplied(t, c))
        {
            return;
        }

        try
        {
            NotifiedVersion.RequireStop(t, JsonRead.AsString(c["stop_at"]) ?? string.Empty);
            switch (JsonRead.AsString(c["reason"]))
            {
                case "paths" when TaskControl.HasItsPaths(Store, t, Cfg):
                    GoOnWithPaths(t);
                    break;
                case "merge":
                    var check = TaskControl.CheckMerge(t, []);
                    if (check.Way == MergeWay.OnItsWay)
                    {
                        break;
                    }

                    if (check.Way == MergeWay.NotPossible)
                    {
                        throw new AiflowError(check.Why ?? string.Empty);
                    }

                    TaskControl.RequireHead(t, Gh, JsonRead.AsString(c["head"]) ?? string.Empty);
                    t[TaskKeys.PluginRetries] = Count(t, TaskKeys.PluginRetries) + 1;
                    t[TaskKeys.RetryRequested] = true;
                    MarkCommand(t, c);
                    plugin.Record(Store, t, "отправил PR дальше к мержу", "sent the PR on to the merge", _clock);
                    break;
                default:
                    throw new AiflowError(Lang.L("задача уже не ждёт повтора", "the task no longer waits for a retry"));
            }
        }
        catch (AiflowError e)
        {
            plugin.Refused(Store, JsonRead.Str(t["id"]), "не продолжил задачу", "did not send the task on", e.Message);
        }
    }

    /// <summary>
    /// <c>paths_allowed</c>: the task is not in "needs human": its session asked for a permission and waits for the
    /// answer in the chat. The step of the task tells it (<see cref="TellPaths"/>).
    /// </summary>
    internal void PathsAllowed(JsonObject t, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0
            || TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty)
            || ProtectedPaths.WaitsForWorker(t))
        {
            return;
        }

        var all = (JsonRead.Or(t[TaskKeys.PathsToTell], null) as JsonArray ?? []).Select(JsonRead.Str).Concat(paths).Distinct();
        t[TaskKeys.PathsToTell] = new JsonArray([.. all.Select(p => (JsonNode)p)]);
        Store.SaveTask(t);
    }

    /// <summary>
    /// Tells the session which protected paths the user (or, for a task of a goal, aiflow itself) allowed; a session
    /// that works finds it out itself. True: the session was woken in this pass.
    /// </summary>
    private bool TellPaths(JsonObject t)
    {
        if (JsonRead.Or(t[TaskKeys.PathsToTell], null) is not JsonArray paths)
        {
            return false;
        }

        var role = JsonRead.AsString(t["state"]) == DesignStage.State ? DesignStage.Role
            : Cur(t, "worker") is not null ? "worker" : "planner";
        if (TaskStates.Terminal.Contains(JsonRead.AsString(t["state"]) ?? string.Empty)
            || ProtectedPaths.WaitsForWorker(t)
            || SState(Cur(t, role)) == "working")
        {
            t.Remove(TaskKeys.PathsToTell);
            return false;
        }

        if (HeldWake(t, role) || (role == "worker" && !Withdraw(t)))
        {
            return false; // the next pass tells it
        }

        if (!Wake(t, role, P.PathsAllowedPrompt(t, Cfg, [.. paths.Select(JsonRead.Str)]), why: "paths"))
        {
            return false; // the next pass tells it
        }

        t.Remove(TaskKeys.PathsToTell);
        t.Remove("waits");
        Touch(t, role);
        return true;
    }

    /// <summary>A config value (a number or its text) as a number; null when it is empty, 0 or not a number.</summary>
    private static double? Float(JsonNode? node)
    {
        if (!JsonRead.Truthy(node))
        {
            return null;
        }

        if (node is JsonValue v && v.TryGetValue<double>(out var d))
        {
            return d;
        }

        return double.TryParse(JsonRead.Str(node), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
