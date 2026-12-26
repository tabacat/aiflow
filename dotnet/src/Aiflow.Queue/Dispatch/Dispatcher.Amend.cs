using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools.Sessions;
using P = Aiflow.Queue.Prompts.Prompts;

namespace Aiflow.Queue.Dispatch;

/// <summary>The user's amendments to a running task: the PR comments, the hook inbox and the wake with an amendment.</summary>
public partial class Dispatcher
{
    /// <summary>A new amendment of the task, with its event. Returns the amendment.</summary>
    public JsonObject AddAmendment(JsonObject t, string text, string source, string? at = null, string? author = null)
    {
        var am = SetDefaultArray(t, "amendments");
        var n = am.Count + 1;
        var item = new JsonObject
        {
            ["n"] = n,
            ["at"] = string.IsNullOrEmpty(at) ? Iso() : at,
            ["text"] = text.Trim(),
            ["source"] = source,
            ["author"] = author,
            ["delivered_at"] = null,
        };
        am.Add(item);
        var id = JsonRead.Str(t["id"]);
        Store.Log(id, new JsonObject { ["amendment"] = item.DeepClone() });
        var pr = JsonRead.Str(t["pr"]);
        var who = JsonRead.Str(JsonValue.Create(author));
        Emit(t, "amended", Lang.L($"{id}: дополнение №{n} принято"
                + (source == "comment" ? $" (комментарий {who} в PR #{pr})" : string.Empty),
                $"{id}: addition #{n} accepted" + (source == "comment" ? $" (comment by {who} in PR #{pr})" : string.Empty)),
            key: $"amend:{n}");
        return item;
    }

    /// <summary>
    /// An amendment from the panel or the CLI also goes to the PR as a comment: for the history and for the check in
    /// <c>aiflow review</c>.
    /// </summary>
    public void PostAmendment(JsonObject t, JsonObject item)
    {
        if (!JsonRead.Truthy(t["pr"]))
        {
            return;
        }

        var id = JsonRead.Str(t["id"]);
        var n = JsonRead.Int(item["n"]) ?? 0;
        var tmp = Path.Combine(Store.Runs, id, $"amend-{n}.md");
        var head = $"**Addition to the task, #{n}**";
        Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
        File.WriteAllBytes(tmp, AiflowJson.TextModeBytes(
            $"{Comments.HumanMarker}\n{Comments.AmendMarker}\n{Amendments.Marker(n)}\n{head}\n\n{JsonRead.Str(item["text"])}\n"));
        Gh.Call(["pr", "comment", JsonRead.Str(t["pr"]), "--body-file", tmp]);
        Unlink(tmp);
    }

    /// <summary>
    /// The human's comments in the PR after the implementation started are amendments. An approved PR has an
    /// implementation in every state of the task, also when the task never had a plan.
    /// </summary>
    public void ScanComments(JsonObject t)
    {
        var st = JsonRead.AsString(t["state"]);
        var approval = TaskApproval.Of(t);
        if (!JsonRead.Truthy(t["pr"]) || !(TaskStates.WorkerStages.Contains(st ?? string.Empty) || st == "approved"
                || approval.Plan || approval.Reviewed))
        {
            return;
        }

        if (!t.ContainsKey("comments_seen_at"))
        {
            t["comments_seen_at"] = JsonRead.Truthy(t["plan_seen_at"]) ? t["plan_seen_at"]!.DeepClone() : Iso();
        }

        var seen = JsonRead.AsString(t["comments_seen_at"]);
        var comments = (JsonRead.Or(Gh.Pr(PrNumber(t), "comments")["comments"], null) as JsonArray ?? []).OfType<JsonObject>().ToList();
        foreach (var f in comments.Select(c => Comments.Foreign(c, "comment")).OfType<JsonObject>())
        {
            EmitForeign(t, f);
        }

        // only a trusted author amends the task: a comment of an outside account never reaches an agent
        var fresh = comments
            .Where(c => Comments.IsTrustedAuthor(c) && Comments.IsHumanComment(c) && Time.After(JsonRead.AsString(c["createdAt"]), seen))
            .OrderBy(c => Time.ParseIso(JsonRead.AsString(c["createdAt"])))
            .ToList();
        foreach (var c in fresh)
        {
            AddAmendment(t, JsonRead.AsString(JsonRead.Or(c["body"], null)) ?? string.Empty, "comment", JsonRead.AsString(c["createdAt"]),
                JsonRead.AsString((JsonRead.Or(c["author"], null) as JsonObject)?["login"]));
        }

        if (fresh.Count > 0)
        {
            t["comments_seen_at"] = fresh[^1]["createdAt"]?.DeepClone();
        }
    }

    /// <summary>
    /// An event about a comment of an outside account in the task PR (<see cref="Comments.Foreign"/>): login and link,
    /// never the text; once per comment id, also when both the dispatcher and the review round saw it.
    /// </summary>
    public void EmitForeign(JsonObject t, JsonObject f)
    {
        // Every id already told, without a cap: the keys of Emit keep only the last 100 events of the task, and each pass
        // walks every comment of the PR again. A capped list would let the oldest ids fall out and be told again on every
        // pass once a PR has more outside comments than the cap.
        var id = JsonRead.Str(f["id"]);
        var told = SetDefaultArray(t, TaskKeys.ForeignTold);
        if (told.Any(x => JsonRead.AsString(x) == id))
        {
            return;
        }

        told.Add(id);

        var pr = JsonRead.Str(t["pr"]);
        var login = JsonRead.Str(f["login"]);
        var url = JsonRead.Str(f["url"]);
        Emit(t, "foreign_comment", Lang.L($"В PR #{pr} пишет посторонний аккаунт {login}: {url}",
            $"An outside account {login} commented in PR #{pr}: {url}"), key: $"foreign:{JsonRead.Str(f["id"])}");
    }

    /// <summary>Marks the amendments that the hook already gave to the working session.</summary>
    public void SyncInbox(JsonObject t)
    {
        var (_, done) = AiflowPaths.InboxDirs();
        if (!Directory.Exists(done))
        {
            return;
        }

        var id = JsonRead.Str(t["id"]);
        foreach (var f in Directory.EnumerateFiles(done, "*.json"))
        {
            var d = AiflowJson.Read(f) as JsonObject ?? [];
            if (JsonRead.AsString(d["project"]) != Root || JsonRead.AsString(d["task"]) != id)
            {
                continue;
            }

            var ns = (JsonRead.Or(d["ns"], null) as JsonArray ?? []).Select(JsonRead.Int).Where(x => x is not null).ToHashSet();
            foreach (var a in (JsonRead.Or(t["amendments"], null) as JsonArray ?? []).OfType<JsonObject>())
            {
                if (ns.Contains(JsonRead.Int(a["n"])) && !JsonRead.Truthy(a["delivered_at"]))
                {
                    a["delivered_at"] = JsonRead.Truthy(d["at"]) ? d["at"]!.DeepClone() : Iso();
                    a["via"] = "hook";
                }
            }

            Unlink(f);
        }
    }

    /// <summary>Removes the inbox files of every session of the task.</summary>
    public void DropInbox(JsonObject t)
    {
        var (inbox, _) = AiflowPaths.InboxDirs();
        if (!Directory.Exists(inbox))
        {
            return;
        }

        foreach (var (_, list) in JsonRead.Or(t["sessions"], null) as JsonObject ?? [])
        {
            foreach (var e in (list as JsonArray ?? []).OfType<JsonObject>())
            {
                var sid = SessionUuid(e);
                if (!string.IsNullOrEmpty(sid))
                {
                    Unlink(Path.Combine(inbox, $"{sid}.json"));
                }
            }
        }
    }

    /// <summary>
    /// What became of the amendments that wait in a session for the answer to its question (<c>held</c>: the session and
    /// the id of the message): one that the agent got is delivered; one that a stop or a new session of the role cost its
    /// place is undelivered again.
    /// </summary>
    private void SyncHeld(JsonObject t)
    {
        var given = new List<JsonObject>();
        foreach (var a in Amendments.Active(t).Where(a => a["held"] is JsonObject))
        {
            var sid = JsonRead.Str(a["held"]!["sid"]);
            var record = HostedSessions.Read(sid);
            if (record is null && File.Exists(HostedSessions.RecordPath(sid)))
            {
                continue; // the record cannot be read now: the next pass knows
            }

            var current = (t["sessions"] as JsonObject ?? []).Any(kv => JsonRead.AsString(Cur(t, kv.Key)?["id"]) == sid);
            switch (current ? HolderStart.StateOf(record, JsonRead.Str(a["held"]!["id"])) : WaitState.Lost)
            {
                case WaitState.Given:
                    given.Add(a);
                    break;
                case WaitState.Lost:
                    a.Remove("held");
                    break;
                default:
                    break;
            }
        }

        if (given.Count > 0)
        {
            var sid = JsonRead.Str(given[^1]["held"]!["sid"]);
            var role = (t["sessions"] as JsonObject ?? []).First(kv => JsonRead.AsString(Cur(t, kv.Key)?["id"]) == sid).Key;
            P.MarkDelivered(given, "answer", _clock);
            TellDelivered(t, role, given);
        }
    }

    private void TellDelivered(JsonObject t, string role, List<JsonObject> items)
    {
        var id = JsonRead.Str(t["id"]);
        var whom = role switch { "planner" => "планировщику", DesignStage.Role => "дизайнеру", _ => "исполнителю" };
        Emit(t, "amend_delivered", Lang.L($"{id}: дополнение передано {whom}", $"{id}: addition passed to the {role}"),
            key: $"amend_delivered:{JsonRead.Str(items[^1]["n"])}");
    }

    // gives the amendments to a session that works or asks: they wait there while a question of the agent is open
    private bool HandOver(JsonObject t, HolderCli holder, string sid, string text, List<JsonObject> items)
    {
        string? sent;
        string error;
        var message = string.Empty;
        var held = false;
        if (InGoal(t))
        {
            (sent, error) = holder.Send(sid, text, "queue"); // nobody answers the questions of a goal: this withdraws an open one
        }
        else
        {
            (sent, error, message, held) = holder.SendAmendment(sid, text);
        }

        if (sent is null)
        {
            Store.Log(JsonRead.Str(t["id"]), new JsonObject { ["amend_send_failed"] = Head(error, 300) });
            return false;
        }

        if (!held)
        {
            P.MarkDelivered(items, "send", _clock);
            return true;
        }

        foreach (var a in items)
        {
            a["held"] = new JsonObject { ["sid"] = sid, ["id"] = message };
        }

        return true;
    }

    // the session of the role goes on with an amendment: the task leaves the stage that waited for the end of its turn
    private void GoesOn(JsonObject t, string role, string st)
    {
        if (role == "planner")
        {
            t["revising"] = true;
            if (st == "answered")
            {
                SetState(t, "discussing", Lang.L("продолжение вопроса", "the question goes on"));
            }
        }
        else if (role == "worker")
        {
            ReleaseLock(t);
            SetState(t, "in_progress", Lang.L("дополнение пользователя", "addition from the user"));
        }

        t["state_at"] = Iso(); // "ended the turn without a report" counts again
    }

    /// <summary>
    /// Delivers the amendments not delivered yet. A working session gets them in its turn or through the hook inbox; in a
    /// session that asks the user they wait for the answer; a session that ended its turn is woken with them. True: the
    /// session or the stage of the task changed in this pass.
    /// </summary>
    public bool HandleAmendments(JsonObject t)
    {
        var st = JsonRead.AsString(t["state"]);
        var id = JsonRead.Str(t["id"]);
        SyncHeld(t);
        if (TaskStates.Terminal.Contains(st ?? string.Empty) || st == "needs_human")
        {
            if (JsonRead.Truthy(t["amendments"]))
            {
                DropInbox(t); // a non-empty inbox makes the hook start aiflow in each session
            }

            return false;
        }

        try
        {
            ScanComments(t);
        }
        catch (AiflowError ex)
        {
            Store.Log(id, new JsonObject { ["scan_comments_failed"] = Head(ex.Message, 300) });
        }

        SyncInbox(t);
        var pending = Amendments.Active(t).Where(a => !JsonRead.Truthy(a["delivered_at"]) && a["held"] is not JsonObject).ToList();
        if (pending.Count == 0 && JsonRead.Truthy(t["amendments"]))
        {
            DropInbox(t);
        }

        if (pending.Count == 0 || st is "new" or "approved")
        {
            return false; // they go into the launch prompt of the session
        }

        var role = TaskStates.WorkerStages.Contains(st ?? string.Empty) ? "worker" : st == DesignStage.State ? DesignStage.Role : "planner";
        var e = Cur(t, role);
        var s = SState(e);
        var (inbox, _) = AiflowPaths.InboxDirs();
        var sid = SessionUuid(e);
        if (role == "worker" && s is "working" or "done" or "blocked" && !Withdraw(t))
        {
            return false; // the approval did not see the amendment: it is delivered in the pass that withdraws the approval
        }

        // The hook takes the inbox, and only a working session runs the hook. A session that is blocked without an open
        // question in its chat has already ended its turn: the user's answer stayed in the inbox and the session kept
        // waiting for it. It is woken as a finished one.
        // an agent that takes no message mid-turn (Qwen Code, Cursor CLI) gets it from the inbox hook, else from the wake after the turn
        if (s == "working" && !string.IsNullOrEmpty(sid) && Clis.Of(JsonRead.Str(e!["id"])) is HolderCli { SteersMidTurn: true } holder)
        {
            // a holder session takes a message mid-turn: no hook, no inbox
            HandOver(t, holder, JsonRead.Str(e["id"]), P.AmendPrompt(t, role, st!, pending, live: true), pending);
            return false;
        }

        if (AsksUser(t, Sess(e)) && Clis.Of(JsonRead.Str(e!["id"])) is HolderCli asking)
        {
            // Its turn goes on after the answer, so this is no wake: the user can still answer the card.
            if (!string.IsNullOrEmpty(sid))
            {
                Unlink(Path.Combine(inbox, $"{sid}.json"));
            }

            if (!HandOver(t, asking, JsonRead.Str(e["id"]), P.AmendPrompt(t, role, st!, pending, live: true), pending))
            {
                return false;
            }

            GoesOn(t, role, st!);
            if (pending.TrueForAll(a => JsonRead.Truthy(a["delivered_at"])))
            {
                TellDelivered(t, role, pending);
            }

            return true;
        }

        if (s == "working")
        {
            if (!string.IsNullOrEmpty(sid))
            {
                var ns = new JsonArray([.. pending.Select(a => a["n"]?.DeepClone())]);
                var data = new JsonObject
                {
                    ["project"] = Root,
                    ["task"] = id,
                    ["ns"] = ns,
                    ["text"] = P.AmendPrompt(t, role, st!, pending, live: true),
                };
                var f = Path.Combine(inbox, $"{sid}.json");
                var old = (AiflowJson.Read(f) as JsonObject)?["ns"];
                if (!JsonNode.DeepEquals(old, ns))
                {
                    AiflowJson.Write(f, data);
                }
            }

            return false;
        }

        if (s is not ("done" or "blocked"))
        {
            return false; // failed, stopped or gone: delivered when the session is resumed
        }

        // The approval is withdrawn before this check, not after it: an auto-merge would merge the PR without the amendment.
        if (HeldWake(t, role))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(sid))
        {
            Unlink(Path.Combine(inbox, $"{sid}.json"));
        }

        if (!Wake(t, role, P.AmendPrompt(t, role, st!, pending, live: false), why: "amend"))
        {
            return false;
        }

        P.MarkDelivered(pending, "wake", _clock);
        GoesOn(t, role, st!);
        TellDelivered(t, role, pending);
        return true;
    }

    // removes the file; a missing one is no error
    private static void Unlink(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
