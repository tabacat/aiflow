using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.Queue;

/// <summary>New tasks for one project. <see cref="Tasks"/> makes them under the queue lock, normalized by <see cref="TaskIntake"/>.</summary>
public sealed record IntakeCall(Store Store, Func<IReadOnlyList<JsonObject>> Tasks)
{
    /// <summary>The ids that asked for the interface design, also where the normalization drops the request.</summary>
    public IReadOnlySet<string> DesignAsked { get; init; } = new HashSet<string>();

    /// <summary>The task that is split: the new tasks are its other parts.</summary>
    public string? SplitOf { get; init; }

    /// <summary>The title of the split task as the first part; empty: it stays.</summary>
    public string? SplitTitle { get; init; }

    /// <summary>The goal the tasks belong to.</summary>
    public string? Goal { get; init; }

    /// <summary>The project the call came from; null: the project of the tasks.</summary>
    public string? HomeRoot { get; init; }

    /// <summary>A task of <see cref="HomeRoot"/>, another project, that waits for the new tasks after the call.</summary>
    public string? Then { get; init; }

    /// <summary>Who queues, for the event text (in the language of the interface); null: a command of the user.</summary>
    public string? Source { get; init; }

    /// <summary>The app plugin that queues (<see cref="TaskKeys.QueuedBy"/>). Only the service gives it.</summary>
    public JsonObject? QueuedBy { get; init; }

    /// <summary>
    /// The run of the only task of the call, one of <see cref="TaskIntake.AgentTask"/>: its files are there before the
    /// task. Only the service gives it.
    /// </summary>
    public AgentIntake? Run { get; init; }
}

/// <summary>What the files of a new run of a plugin agent get (<see cref="AgentRunFiles.Create"/>).</summary>
public sealed record AgentIntake(AgentRun Run, string Instructions, JsonNode? Schema);

/// <summary>
/// What was queued. <paramref name="NoDesign"/>: why a task that asked for the interface design does not get it.
/// <paramref name="Resolved"/>: the dependencies named by an id alone and found in a neighbour project.
/// </summary>
public sealed record IntakeResult(IReadOnlyList<string> Ids, IReadOnlyList<string> NoDesign, IReadOnlyList<string> Resolved);

/// <summary>The one way of a new task into the queue: for <c>aiflow enqueue</c>, the panel and the app plugins.</summary>
public static partial class QueueIntake
{
    /// <summary>The largest length of a task id made from a title.</summary>
    public const int IdMax = 40;

    /// <summary>
    /// Checks the tasks and writes them in one piece, under the lock of the queue pass. Throws <see cref="AiflowError"/>
    /// when a check fails or the queue is busy for 2 minutes; nothing is queued then.
    /// </summary>
    public static IntakeResult Enqueue(IntakeCall call, TimeProvider? clock = null)
    {
        var store = call.Store;
        var homeRoot = call.HomeRoot ?? store.Root;
        var splitOf = call.SplitOf;
        var goalId = call.Goal;

        // the lock of the queue pass: the checks and the writes go in one piece
        var tickLock = new FileLock(Path.Combine(store.Runs, "tick.lock"), staleMinutes: 15, clock);
        if (!tickLock.Acquire(120))
        {
            throw new AiflowError(L("очередь занята дольше 2 минут, повторите позже", "the queue is busy for more than 2 minutes, try again later"));
        }

        var noDesign = new List<string>();
        var resolved = new List<string>();
        try
        {
            var tasks = call.Tasks();
            CheckRun(call, tasks);
            var ids = tasks.Select(t => JsonRead.Str(t["id"])).ToList();
            var existing = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var t in store.Tasks())
            {
                existing[JsonRead.Str(t["id"])] = t;
            }

            var parent = !string.IsNullOrEmpty(splitOf) ? existing.GetValueOrDefault(splitOf) : null;
            if (!string.IsNullOrEmpty(goalId))
            {
                var goal = existing.GetValueOrDefault(goalId);
                if (goal is null || JsonRead.Str(goal["kind"]) != "goal" || IsTerminal(goal))
                {
                    throw new AiflowError($"--goal: no goal {goalId} in work, nothing is queued");
                }

                // tasks queued while the goal session decides the round belong to the next round; tasks queued later
                // (after an amendment of the user) to the current one
                var n = Goals.RoundOfNewTask(goal);
                foreach (var t in tasks)
                {
                    if (JsonRead.Str(t["kind"]) != "task")
                    {
                        throw new AiflowError($"--goal: {JsonRead.Str(t["id"])} is kind {JsonRead.Str(t["kind"])}; the tasks of a goal are ordinary tasks");
                    }

                    t["goal"] = goalId;
                    t["goal_round"] = n;
                }
            }

            if (!string.IsNullOrEmpty(splitOf))
            {
                if (parent is null || IsTerminal(parent))
                {
                    throw new AiflowError($"--split-of: no task {splitOf} in work, nothing is queued");
                }

                foreach (var t in tasks)
                {
                    // a part is the same task of the user: the design and the models go with it
                    t["split_of"] = splitOf;
                    foreach (var f in new[] { "ui", "goal", "goal_round" }.Concat(Models.ModelFields))
                    {
                        if (!JsonRead.Truthy(t[f]) && JsonRead.Truthy(parent[f]))
                        {
                            t[f] = parent[f]!.DeepClone();
                        }
                    }

                    // the user already gave the approval to the whole task, so a task session can pass it on
                    if (TaskStates.IsAutoApproved(parent) && TaskStates.WhyNoAutoApprove(t) is null)
                    {
                        t[TaskKeys.AutoApprove] = parent[TaskKeys.AutoApprove]!.DeepClone();
                    }
                }
            }

            var fixer = existing.Values.FirstOrDefault(x => JsonRead.Truthy(x["base_fix"]) && !IsTerminal(x)) is { } fx ? JsonRead.Str(fx["id"]) : null;
            foreach (var t in tasks)
            {
                var tid = JsonRead.Str(t["id"]);
                if (existing.TryGetValue(tid, out var old) && !IsTerminal(old))
                {
                    throw new AiflowError(L($"задача {tid} уже есть в очереди", $"task {tid} is already in the queue"));
                }

                if (JsonRead.Truthy(t["base_fix"]) && fixer is not null)
                {
                    throw new AiflowError($"{fixer} already fixes the red base branch, nothing is queued. Add the user's "
                                          + $"words to it: takt amend {fixer} --file <file>");
                }

                var depends = t["depends_on"] as JsonArray ?? [];
                for (var i = 0; i < depends.Count; i++)
                {
                    var d = JsonRead.Str(depends[i]);
                    if (Deps.SplitDep(d).Project is null && !ids.Contains(d) && !existing.ContainsKey(d))
                    {
                        try
                        {
                            d = ForeignDep(store, homeRoot, d);
                        }
                        catch (AiflowError e)
                        {
                            throw new AiflowError($"{tid}: {e.Message}");
                        }

                        depends[i] = d;
                        resolved.Add(d);
                    }

                    if (Deps.SplitDep(d).Project is not null)
                    {
                        var other = Deps.DepTask(store, d).Task;
                        if (other is null || other.Count == 0 || JsonRead.Str(other["state"]) == "cancelled")
                        {
                            throw new AiflowError(L($"{tid}: зависимости {d} нет или она снята", $"{tid}: dependency {d} does not exist or is cancelled"));
                        }

                        if (call.Then is { Length: > 0 } then && d == $"{Name(homeRoot)}/{then}")
                        {
                            throw new AiflowError(L($"{tid} ждёт {d}, а --then {then} ставит {then} ждать {tid}: получится круг. Оставьте что-то одно",
                                $"{tid} waits for {d}, and --then {then} makes {then} wait for {tid}: that is a cycle. Keep only one"));
                        }

                        continue;
                    }

                    if (!ids.Contains(d) && JsonRead.Str(existing[d]["state"]) == "cancelled")
                    {
                        throw new AiflowError(L($"{tid}: зависимость {d} снята — она не выполнится", $"{tid}: dependency {d} is cancelled, it will not be done"));
                    }
                }
            }

            foreach (var t in tasks.Where(t => call.DesignAsked.Contains(JsonRead.Str(t["id"]))))
            {
                if (WhyNoDesign(store, t) is { } why)
                {
                    t.Remove(TaskKeys.Design);
                    noDesign.Add($"{JsonRead.Str(t["id"])}: {why}");
                }
            }

            var cycle = DependencyCycle(tasks);
            if (cycle.Count > 0)
            {
                throw new AiflowError(L("зависимости замкнуты в цикл: ", "the dependencies form a cycle: ") + string.Join(" → ", cycle));
            }

            foreach (var t in tasks)
            {
                var tid = JsonRead.Str(t["id"]);
                if (!TaskStates.IsTaskFolder(tid))
                {
                    throw new AiflowError(L($"недопустимый id задачи: {AiflowJson.Line(tid)}", $"not a task id: {AiflowJson.Line(tid)}"));
                }

                var old = Path.Combine(store.Runs, tid);
                if (Directory.Exists(old) || File.Exists(old))
                {
                    // a finished task with the same id goes to the archive with its reports
                    var arch = Path.Combine(store.Runs, ".archive", $"{tid}-{Time.Now(clock):yyyyMMdd-HHmmss}");
                    Directory.CreateDirectory(Path.GetDirectoryName(arch)!);
                    if (Directory.Exists(old))
                    {
                        Directory.Move(old, arch);
                    }
                    else
                    {
                        File.Move(old, arch); // a file with the name of the task goes there too
                    }
                }

                if (call.QueuedBy is { } by)
                {
                    t[TaskKeys.QueuedBy] = by.DeepClone();
                }

                if (call.Run is { } run)
                {
                    AgentRunFiles.Of(store, tid).Create(run.Run, run.Instructions, run.Schema);
                }

                store.SaveTask(t);
                var note = call.Source ?? (JsonRead.Truthy(t["complexity"]) ? JsonRead.Str(t["complexity"]) : null);
                store.Event("enqueued", tid, L($"{tid}: поставлена в очередь", $"{tid}: queued") + (note is null ? string.Empty : $" ({note})"));
            }

            if (parent is not null)
            {
                MarkSplit(store, parent, ids, call.SplitTitle, clock);
            }

            return new IntakeResult(ids, noDesign, resolved);
        }
        finally
        {
            tickLock.Release();
        }
    }

    // a run of a plugin agent comes alone, with its files; a task of that kind without them could never start
    private static void CheckRun(IntakeCall call, IReadOnlyList<JsonObject> tasks)
    {
        if (call.Run is not { } run)
        {
            if (tasks.Any(TaskStates.IsAgent))
            {
                throw new AiflowError(L("запуск агента плагина ставит в очередь только служба Takt", "only the Takt service queues a run of a plugin agent"));
            }

            return;
        }

        if (tasks.Count != 1 || !TaskStates.IsAgent(tasks[0]) || call.Goal is { Length: > 0 } || call.SplitOf is { Length: > 0 } || call.Then is { Length: > 0 }
            || (tasks[0]["depends_on"] as JsonArray ?? []).Count > 0)
        {
            throw new AiflowError(L("запуск агента плагина — одна задача без цели, частей и зависимостей", "a run of a plugin agent is one task without a goal, parts or dependencies"));
        }

        AgentRunFiles.CheckSchema(run.Run, run.Schema);
    }

    // the task stays as the first part and names the others
    private static void MarkSplit(Store store, JsonObject parent, List<string> ids, string? title, TimeProvider? clock)
    {
        var into = (parent["split_into"] as JsonArray ?? []).Select(JsonRead.Str).Concat(ids).Distinct(StringComparer.Ordinal);
        parent["split_into"] = new JsonArray([.. into.Select(x => (JsonNode?)x)]);
        var firstTitle = (title ?? string.Empty).Trim();
        if (firstTitle.Length > 0)
        {
            // the task became the first part: its old title describes the whole work
            parent["title"] = firstTitle;
        }

        if (parent["history"] is not JsonArray history)
        {
            parent["history"] = history = [];
        }

        history.Add(new JsonObject
        {
            ["at"] = Time.Iso(clock),
            ["event"] = "split",
            ["into"] = new JsonArray([.. ids.Select(x => (JsonNode?)x)]),
        });
        store.SaveTask(parent);
        var tid = JsonRead.Str(parent["id"]);
        store.Event("split", tid, L($"{tid}: задача разбита — она остаётся первой частью, остальные части: ",
            $"{tid}: the task is split, it stays the first part; the other parts: ") + string.Join(", ", ids));
    }

    /// <summary>
    /// A cycle in <c>depends_on</c> inside the batch (existing tasks cannot close one: they do not name new tasks).
    /// Returns the path of the cycle, or an empty list.
    /// </summary>
    public static List<string> DependencyCycle(IReadOnlyList<JsonObject> tasks)
    {
        var deps = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            deps[JsonRead.Str(t["id"])] = [.. (t["depends_on"] as JsonArray ?? []).Select(JsonRead.Str)];
        }

        var done = new HashSet<string>(StringComparer.Ordinal);

        List<string> Walk(string node, List<string> path)
        {
            var at = path.IndexOf(node);
            if (at >= 0)
            {
                return [.. path[at..], node];
            }

            if (done.Contains(node) || !deps.TryGetValue(node, out var next))
            {
                return [];
            }

            foreach (var d in next)
            {
                var found = Walk(d, [.. path, node]);
                if (found.Count > 0)
                {
                    return found;
                }
            }

            done.Add(node);
            return [];
        }

        foreach (var tid in deps.Keys)
        {
            var found = Walk(tid, []);
            if (found.Count > 0)
            {
                return found;
            }
        }

        return [];
    }

    /// <summary>
    /// A task id from a title: lowercase latin letters and digits, a hyphen for the rest, at most
    /// <see cref="IdMax"/> characters. Nothing left: <c>task-&lt;6 hex&gt;</c>. A taken id (a task, or a folder in
    /// <c>runs</c>) gets <c>-2</c>, <c>-3</c>… within the same length.
    /// </summary>
    public static string TaskIdFor(Store store, string? title)
    {
        var slug = NotIdRegex().Replace((title ?? string.Empty).ToLowerInvariant(), "-").Trim('-');
        var baseId = (slug.Length > IdMax ? slug[..IdMax] : slug).Trim('-');
        if (baseId.Length == 0)
        {
            baseId = "task-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));
        }

        bool Taken(string tid) => !TaskStates.IsTaskFolder(tid) || store.Task(tid) is not null || Path.Exists(Path.Combine(store.Runs, tid));

        if (!Taken(baseId))
        {
            return baseId;
        }

        for (var n = 2; ; n++)
        {
            var tail = $"-{n}";
            var head = baseId.Length > IdMax - tail.Length ? baseId[..(IdMax - tail.Length)] : baseId;
            var tid = head.TrimEnd('-') + tail;
            if (!Taken(tid))
            {
                return tid;
            }
        }
    }

    // A dependency named by an id alone that the project of the task does not have is a task of a neighbour project:
    // "project/id". The project the call came from goes first; then the others, when exactly one of them has a task
    // with this id.
    private static string ForeignDep(Store store, string homeRoot, string dep)
    {
        var others = Deps.Neighbours(store.Root);
        var found = others.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Where(kv => new Store(kv.Value).Task(dep) is { } t && t["state"] is { } st && JsonRead.Str(st) != "cancelled")
            .Select(kv => kv.Key)
            .ToList();
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var home = !string.Equals(RealPath.Resolve(homeRoot), RealPath.Resolve(store.Root), cmp) ? Name(homeRoot) : null;
        if (home is not null && found.Contains(home))
        {
            return $"{home}/{dep}";
        }

        if (found.Count == 1)
        {
            return $"{found[0]}/{dep}";
        }

        if (found.Count > 0)
        {
            var list = string.Join(", ", found);
            throw new AiflowError(L($"зависимость {dep}: задача с таким id есть в проектах {list} — напишите <проект>/{dep}",
                $"dependency {dep}: a task with this id is in the projects {list}: write <project>/{dep}"));
        }

        var name = Name(store.Root);
        throw new AiflowError(L($"неизвестная зависимость {dep}: такой задачи нет ни в проекте {name}, ни в соседних",
                                  $"unknown dependency {dep}: there is no such task in the project {name} or in the others")
                              + (others.Count > 0 ? $" ({string.Join(", ", others.Keys.Order(StringComparer.Ordinal))})" : string.Empty)
                              + L(". Задача другого проекта пишется как <проект>/<id>", ". A task of another project is written as <project>/<id>"));
    }

    // the task goes the usual way then: the stage needs the preview of the project and a user who decides
    private static string? WhyNoDesign(Store store, JsonObject t) =>
        JsonRead.Str(t["kind"]) != "task" ? L("он есть только у обычных задач (kind: task)", "only ordinary tasks (kind: task) have it")
        : JsonRead.Truthy(t["goal"]) ? L("у задач цели его нет: решать там некому", "tasks of a goal do not have it: nobody is there to decide")
        : !DesignStage.Available(store.Config()) ? DesignStage.NoPreviewText()
        : null;

    private static bool IsTerminal(JsonObject t) => TaskStates.Terminal.Contains(JsonRead.Str(t["state"]));

    private static string Name(string root) => Path.GetFileName(root.TrimEnd('/', '\\'));

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotIdRegex();
}
