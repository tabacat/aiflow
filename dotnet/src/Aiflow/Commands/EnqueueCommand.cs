using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using Aiflow.Queue;
using Aiflow.Queue.Prompts;
using static Aiflow.Core.Lang;

namespace Aiflow.Commands;

/// <summary><c>aiflow enqueue</c>: checks the tasks of the call and puts them into the queue.</summary>
public static partial class EnqueueCommand
{
    /// <summary>Messages older than this many hours are not attached to a new task.</summary>
    public const int UserPromptsHours = 6;

    /// <summary>How many seconds the command waits for the planner sessions.</summary>
    public const double WaitSeconds = 60.0;

    public static int Run(CliContext c)
    {
        var a = c.Args;
        var homeRoot = c.Root;
        var root = c.Root;
        var project = a.Str("project");
        var then = a.Str("then");
        var splitOf = a.Str("split_of");
        var goalId = a.Str("goal");
        var homeName = CliContext.Name(homeRoot);
        if (!string.IsNullOrEmpty(goalId) && (!string.IsNullOrEmpty(project) && project != homeName || !string.IsNullOrEmpty(splitOf)))
        {
            throw new AiflowError("--goal: the tasks of a goal are queued in its own project, without --project and --split-of");
        }

        if (!string.IsNullOrEmpty(splitOf) && !string.IsNullOrEmpty(project) && project != homeName)
        {
            throw new AiflowError("--split-of: the parts stay in the project of the task that is split, do not give --project");
        }

        if (!string.IsNullOrEmpty(project) && project != homeName)
        {
            var others = Deps.Neighbours(root);
            if (!others.TryGetValue(project, out var otherRoot))
            {
                var names = string.Join(", ", others.Keys.Order(StringComparer.Ordinal));
                throw new AiflowError($"no project {project} in the Takt service. Projects: " + (names.Length > 0 ? names : "none besides this one"));
            }

            root = otherRoot;
        }
        else
        {
            project = null;
        }

        if (!string.IsNullOrEmpty(then) && !JsonRead.Truthy(c.Store(homeRoot).Task(then)))
        {
            throw new AiflowError(L($"--then: нет задачи {then}", $"--then: no task {then}"));
        }

        var store = c.Store(root);
        if (!store.Initialized)
        {
            throw new AiflowError(L("репозиторий не инициализирован: takt init", "the repository is not set up: takt init"));
        }

        // bytes and an explicit UTF-8: on Windows the console input is in the ANSI code page, and Cyrillic from a
        // heredoc turns into garbage
        var tasks = ReadTasks(c, a.Str("file"), out var designAsked);
        if (tasks.Any(TaskStates.IsAutoApproved))
        {
            AutoApproveCommand.RequireNotTaskSession(c);
        }

        var ids = tasks.Select(t => JsonRead.Str(t["id"])).ToList();
        if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count())
        {
            throw new AiflowError(L("в пачке повторяются id задач", "task ids repeat in the batch"));
        }

        var single = string.IsNullOrEmpty(splitOf) && string.IsNullOrEmpty(goalId);
        if (tasks.Count > 1 && !a.Flag("separate") && single)
        {
            // The coordinator session lives for days and queues tasks by its memory of old rules: the command itself
            // keeps the rule "one message is one task", not only the text of the instructions.
            throw new AiflowError(
                $"{tasks.Count} tasks in one call, nothing is queued. One user message is one task: put small unrelated "
                + "things into ONE task and write its text as a numbered list (one PR, one planner session). "
                + "The current rules: /takt:intake (step 3), or `takt intake-rules` - read them again, "
                + "they change with updates. Repeat with --separate only if the user asked for separate tasks, "
                + "or each task is a feature of its own, or the tasks depend on each other (depends_on).");
        }

        if (tasks.Count == 1 && single)
        {
            // The coordinator retells the message in text and can drop the main point: the words of the user go
            // with the task whole. Not for several tasks: each would get a part that is not its own.
            if (UserMessage(homeRoot, JsonRead.Str(tasks[0]["text"]), c.Clock) is { } said)
            {
                tasks[0]["user_message"] = said;
            }
        }

        var queued = QueueIntake.Enqueue(new IntakeCall(store, () => tasks)
        {
            DesignAsked = designAsked,
            SplitOf = splitOf,
            SplitTitle = a.Str("title"),
            Goal = goalId,
            HomeRoot = homeRoot,
            Then = project is not null ? then : null,
        }, c.Clock);

        if (single)
        {
            ForgetUserPrompts(homeRoot);
        }

        var where = project is not null ? L(" проекта ", " in the project ") + project : string.Empty;
        c.Print(L($"В очереди{where}: {tasks.Count} — ", $"Queued{where}: {tasks.Count}: ") + string.Join(", ", ids));
        foreach (var line in queued.NoDesign)
        {
            c.Print(L("Без этапа «дизайн интерфейса» — ", "Without the stage \"interface design\": ") + line);
        }

        foreach (var d in queued.Resolved.Distinct())
        {
            var (p, i) = Deps.SplitDep(d);
            c.Print(L($"Зависимость {i} — задача проекта {p}: записана как {d}. Планирование начнётся, когда она пойдёт "
                    + "на ревью, работа — после её мержа и публикации",
                $"Dependency {i} is a task of the project {p}: written as {d}. Planning starts when it goes to review, "
                    + "the work after it is merged and published"));
        }

        if (!string.IsNullOrEmpty(then))
        {
            var deps = ids.Select(i => project is not null ? $"{project}/{i}" : i).ToList();
            foreach (var d in deps)
            {
                Prompts.SetAfter(c.Store(homeRoot), then, d, false, c.Clock);
            }

            c.Print(L($"{then} ждёт: ", $"{then} waits for: ") + string.Join(", ", deps));
        }

        var monitorRuns = CliContext.MonitorRuns(store);
        if (!monitorRuns)
        {
            c.Print(L("Монитор не запущен: в сессии оркестратора выполните /takt:resume.",
                "The monitor is not running: run /takt:resume in the orchestrator session."));
        }
        else
        {
            // pass the queue of the project now, not in its turn: one wake for a single task and for a batch
            c.Seams.Service.Poke(store.Root);
        }

        // the links for the answer of the orchestrator: the session is named in the answer, and it should run by then
        if (single)
        {
            PrintOpenLinks(c, root, ids, wait: a.Flag("wait") && !a.Flag("no_wait"), limit: c.Seams.EnqueueWait);
        }

        return 0;
    }

    /// <summary>The file with the messages of the user in this session (the prompt hook writes them).</summary>
    public static string? UserPromptsPath(string root)
    {
        var sid = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID") ?? string.Empty;
        if (sid.Length == 0 || sid.Contains('/') || sid.Contains('\\'))
        {
            return null;
        }

        return Path.Combine(Store.StateDir(root), "user_prompts", $"{sid}.json");
    }

    /// <summary>
    /// The words of the user the coordinator queues a task from: the messages of this session since the last task. Null
    /// when there are none or <paramref name="text"/> already has them whole.
    /// </summary>
    public static string? UserMessage(string root, string text, TimeProvider? clock = null)
    {
        var path = UserPromptsPath(root);
        var items = path is not null && JsonRead.Or(AiflowJson.Read(path), null) is JsonObject data ? data["items"] as JsonArray ?? [] : [];
        var since = Time.Now(clock) - TimeSpan.FromHours(UserPromptsHours);
        var said = items.OfType<JsonObject>()
            .Where(x => (Time.ParseIso(JsonRead.AsString(x["at"])) ?? since) >= since)
            .Select(x => JsonRead.Str(JsonRead.Or(x["text"], string.Empty)).Trim())
            .Where(s => s.Length > 0)
            .ToList();
        if (said.Count == 0)
        {
            return null;
        }

        static string Norm(string s) => Spaces().Replace(s, " ").Trim().ToLowerInvariant();
        return said.All(s => Norm(text).Contains(Norm(s), StringComparison.Ordinal)) ? null : string.Join("\n\n", said);
    }

    /// <summary>The messages went into a task or an amendment: drops them, they are not for the next task.</summary>
    public static void ForgetUserPrompts(string root)
    {
        if (UserPromptsPath(root) is { } path && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Waits until the tasks get their first session (the planner records it when it starts). Does not wait for a task
    /// the queue does not start now: cancelled, paused, waiting for a dependency, on hold, or without a free slot. Does
    /// not hold the queue lock: the service needs it to start the session. Returns the tasks that have a session.
    /// <paramref name="clock"/> gives seconds that never go back, from any start.
    /// </summary>
    public static HashSet<string> WaitPlannerSessions(string root, IReadOnlyList<string> ids, double limit = WaitSeconds, double poll = 1.0,
        Action<TimeSpan>? sleep = null, Func<double>? clock = null)
    {
        sleep ??= Thread.Sleep;
        clock ??= () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        var store = new Store(root);
        var pending = new SortedSet<string>(ids, StringComparer.Ordinal);
        var started = new HashSet<string>(StringComparer.Ordinal);
        var deadline = clock() + limit;
        var conc = JsonRead.Int(JsonRead.Or(store.Config()["concurrency"], 0)) ?? 0;
        while (pending.Count > 0)
        {
            var tasks = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var t in store.Tasks())
            {
                tasks[JsonRead.Str(t["id"])] = t;
            }

            var paused = JsonRead.Truthy(store.Queue()["paused"]);
            // the tasks that take a slot, as Dispatcher.Schedule counts them: with all slots taken, a task that needs
            // one does not start in this pass
            var busy = tasks.Where(kv => (TaskStates.Implementing.Contains(JsonRead.Str(kv.Value["state"])) || JsonRead.Truthy(kv.Value["launching"]))
                                         && !TaskStates.HoldsNoSlot(kv.Value) && !JsonRead.Truthy(kv.Value["hold"]))
                .Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var i in pending.ToList())
            {
                var t = tasks.GetValueOrDefault(i);
                var sessions = t?["sessions"] as JsonObject;
                if (t is not null && TaskStates.SessionRoles.Any(r => JsonRead.Truthy(sessions?[r])))
                {
                    started.Add(i);
                    pending.Remove(i);
                }
                else if (t is not null && JsonRead.Truthy(t["launching"]))
                {
                    // the session starts right now (also in the slot the task took itself)
                }
                else if (t is null || IsTerminal(t) || JsonRead.Truthy(t["hold"]) || paused
                         || Deps.WaitingDeps(store, t, tasks).Count > 0
                         || (conc > 0 && busy.Count(b => b != i) >= conc
                             && !TaskStates.TalkKinds.Append("goal").Contains(JsonRead.Str(t["kind"]))
                             && !TaskStates.HoldsNoSlot(t) && !DesignStage.Pending(t)))
                {
                    pending.Remove(i);
                }
            }

            if (pending.Count == 0 || clock() >= deadline)
            {
                break;
            }

            sleep(TimeSpan.FromSeconds(poll));
        }

        return started;
    }

    /// <summary>
    /// Prints a line with the link to the session of each queued task. Without a service with a panel there are no
    /// links. Interactive terminals outside an agent session get an OSC 8 hyperlink; redirected stdout and agent
    /// sessions get the plain URL so tools that strip ANSI sequences still see it. The wait never breaks the queuing:
    /// any error leaves "the session starts later".
    /// </summary>
    public static void PrintOpenLinks(CliContext c, string root, IReadOnlyList<string> ids, bool wait = true, double? limit = null,
        double poll = 1.0)
    {
        var service = c.Seams.Service;
        var baseUrl = service.PanelUrl();
        if (baseUrl.Length == 0)
        {
            return;
        }

        var key = PanelLinks.ProjectKey(root);
        var started = new HashSet<string>();
        if (wait)
        {
            try
            {
                // the service was woken by the caller (through its pipe); here only the wait for the sessions
                var time = c.Seams.Time;
                started = WaitPlannerSessions(root, ids, limit ?? WaitSeconds, poll, c.Seams.Sleep,
                    () => time.GetTimestamp() / (double)time.TimestampFrequency);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // the session starts later
            }
        }

        var hyperlink = c.Seams.StdoutIsTerminal() && !InAgentSession(c);
        foreach (var i in ids)
        {
            var state = started.Contains(i) ? L("сессия запущена", "session started") : L("сессия запустится позже", "the session starts later");
            var url = PanelLinks.TaskOpenUrl(key, i, baseUrl, app: false);
            var link = hyperlink ? Hyperlink(url, i) : $"{i}: {url}";
            c.Print($"  {link} ({state})");
        }
    }

    /// <summary>An OSC 8 hyperlink: the terminal shows only <paramref name="label"/>, a click opens <paramref name="url"/>.</summary>
    public static string Hyperlink(string url, string label) => $"\u001b]8;;{url}\u001b\\{label}\u001b]8;;\u001b\\";

    private static bool InAgentSession(CliContext c) =>
        !string.IsNullOrEmpty(c.Seams.Environment("TAKT_SESSION"))
        || !string.IsNullOrEmpty(c.Seams.Environment("AIFLOW_SESSION"))
        || !string.IsNullOrEmpty(c.Seams.Environment("CLAUDE_CODE_SESSION_ID"));

    private static bool IsTerminal(JsonObject t) => TaskStates.Terminal.Contains(JsonRead.Str(t["state"]));

    // the tasks of the call: one object or a list, from a file or stdin, in UTF-8 with or without a BOM; designAsked:
    // the ids that asked for the interface design, also where the normalization drops the request
    private static List<JsonObject> ReadTasks(CliContext c, string? file, out HashSet<string> designAsked)
    {
        designAsked = new HashSet<string>(StringComparer.Ordinal);
        byte[] blob;
        if (file is null or "-")
        {
            using var buffer = new MemoryStream();
            c.Stdin.CopyTo(buffer);
            blob = buffer.ToArray();
        }
        else
        {
            blob = File.ReadAllBytes(c.FilePath(file));
        }

        var bytes = blob.AsSpan();
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            bytes = bytes[3..];
        }

        string raw;
        try
        {
            raw = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException e)
        {
            throw new AiflowError(L($"задачи должны быть в UTF-8: {e.Message}", $"tasks must be in UTF-8: {e.Message}"));
        }

        JsonNode? data;
        try
        {
            data = AiflowJson.Parse(raw);
        }
        catch (System.Text.Json.JsonException e)
        {
            // the input is wrong, not the program: one line, not a stack trace
            throw new AiflowError(L($"задачи — не JSON: {e.Message}", $"the tasks are not JSON: {e.Message}"));
        }

        var items = data is JsonArray list ? [.. list] : new List<JsonNode?> { data };
        var tasks = new List<JsonObject>();
        foreach (var x in items)
        {
            var given = x as JsonObject ?? throw new AiflowError(L("задача должна быть JSON-объектом", "a task must be a JSON object"));
            var t = TaskIntake.NormalizeTask(given, c.Clock);
            tasks.Add(t);
            if (JsonRead.Truthy(given["design"]))
            {
                designAsked.Add(JsonRead.Str(t["id"]));
            }
        }

        return tasks;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
