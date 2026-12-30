using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Hooks;
using Aiflow.Queue.Prompts;
using static Aiflow.Core.Lang;

namespace Aiflow.Commands;

/// <summary>
/// <c>aiflow auto-approve</c>: turns automatic approval of tasks on or off. The session of a task cannot turn it on: it
/// would approve its own plan.
/// </summary>
public static class AutoApproveCommand
{
    // a Claude session has the second one, a session of another CLI the first
    private static readonly string[] SessionVariables = ["TAKT_SESSION", "AIFLOW_SESSION", "CLAUDE_CODE_SESSION_ID"];

    /// <summary>
    /// "project/id" is a task of a neighbour. <c>--all</c>: every unfinished task of this project. Exit code 1 when a named task cannot have automatic approval; the other named tasks are changed.
    /// </summary>
    public static int Run(CliContext c)
    {
        var ids = c.Args.List("ids") ?? [];
        var all = c.Args.Flag("all");
        var on = !c.Args.Flag("off");
        if (all == ids.Count > 0)
        {
            throw new AiflowError(L("нужны id задач или --all, что-то одно: takt auto-approve <id>…",
                "give task ids or --all, one of them: takt auto-approve <id>…"));
        }

        if (on)
        {
            RequireNotTaskSession(c);
        }

        var here = c.Store(c.Root);
        List<(string Name, Store Store, JsonObject Task)> targets = all
            ? [.. here.Tasks().Where(t => on ? !TaskStates.Terminal.Contains(JsonRead.Str(t["state"])) : TaskStates.IsAutoApproved(t))
                .Select(t => (JsonRead.Str(t["id"]), here, t))]
            : [.. ids.Distinct(StringComparer.Ordinal).Select(id => Named(here, id))];

        var changed = new List<string>();
        var skipped = new List<string>();
        var refused = false;
        foreach (var (name, store, t) in targets)
        {
            var no = TaskStates.WhyNoAutoApprove(t);
            if (no is not null || TaskStates.IsAutoApproved(t) == on)
            {
                refused |= no is not null && !all;
                skipped.Add($"{name} — " + (no ?? (on ? L("уже включено", "already on") : L("уже выключено", "already off"))));
                continue;
            }

            TickCommand.QueueOrApply(c, store, new JsonObject { ["cmd"] = "auto_approve", ["id"] = t["id"]?.DeepClone(), ["on"] = on, ["by"] = "cli" });
            changed.Add(name);
        }

        if (changed.Count > 0)
        {
            c.Print((on ? L("Автоодобрение включено: ", "Automatic approval is on: ") : L("Автоодобрение выключено: ", "Automatic approval is off: "))
                + string.Join(", ", changed));
        }

        foreach (var line in skipped)
        {
            c.Print(L("Пропущена: ", "Skipped: ") + line);
        }

        if (targets.Count == 0)
        {
            c.Print(on ? L("Незавершённых задач нет.", "There are no unfinished tasks.")
                : L("Автоодобрение ни у одной задачи не включено.", "No task has automatic approval."));
        }

        return refused ? 1 : 0;
    }

    /// <summary>
    /// Refuses the call from the session of a task: <c>&lt;home&gt;/guard/</c> has a file for each of them (the search hook
    /// knows them by it too). The coordinator has none. A barrier against an agent that approves its own plan, not a
    /// protection from a hostile one.
    /// </summary>
    internal static void RequireNotTaskSession(CliContext c)
    {
        foreach (var name in SessionVariables)
        {
            if (c.Seams.Environment(name) is { } sid && SearchGuard.IsSessionId(sid)
                && File.Exists(Path.Combine(AiflowPaths.Home(), "guard", $"{sid}.json")))
            {
                throw new AiflowError(L("сессия задачи не включает автоодобрение: это решает пользователь. Попросите его "
                        + "включить его в меню задачи в панели или сказать об этом координатору",
                    "the session of a task cannot turn on automatic approval: the user decides it. Ask the user to turn it on in "
                        + "the menu of the task in the panel, or to tell the coordinator"));
            }
        }
    }

    private static (string Name, Store Store, JsonObject Task) Named(Store here, string id)
    {
        var (store, tid) = Prompts.TaskRef(here, id);
        return (id, store, store.Task(tid) ?? throw new AiflowError(L($"нет задачи {id}", $"no task {id}")));
    }
}
