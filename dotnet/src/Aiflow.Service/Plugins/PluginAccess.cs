using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Notifications;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;
using Aiflow.PluginHost;
using Aiflow.Queue;
using Aiflow.Service.Actions;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>A project of the registry. <paramref name="AddedAt"/>: when the user added it; null in a file of an old version.</summary>
public sealed record PluginProject(string Id, string Root, DateTimeOffset? AddedAt)
{
    public string Name => Path.GetFileName(Root.TrimEnd('/', '\\'));

    public static PluginProject Of(string root, DateTimeOffset? addedAt = null) => new(PanelLinks.ProjectKey(root), root, addedAt);
}

/// <summary>
/// What the API of the plugins needs of the service. <paramref name="Hurry"/>: a queue pass of this root now.
/// <paramref name="Panel"/>: the address of the panel for a click on a notification.
/// </summary>
public sealed record PluginAccess(Func<IReadOnlyList<PluginProject>> Projects, Action<string> Hurry, ToastQueue Toasts, Func<ToastPanel> Panel)
{
    /// <exception cref="PluginCallException">There is no such project.</exception>
    internal PluginProject Project(string? id) =>
        Projects().FirstOrDefault(p => p.Id == id)
        ?? throw Failed(L($"проекта {id} нет в aiflow", $"aiflow has no project {id}"));

    internal static PluginCallException Failed(string message) => new(PluginCallException.Failed, message);
}

/// <summary>The tasks as the plugins see them, and their own new tasks.</summary>
internal sealed class PluginTasks(PluginAccess access, TimeProvider clock)
{
    private const int MaxList = 500;
    private const int MaxTitle = 200;
    private const int MaxText = 20_000;
    private const int MaxKey = 200;

    // one for each plugin id: the search for the key, the limit and the new task are one step
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _queuing = new(StringComparer.Ordinal);

    public TaskList List(string plugin, TaskFilter filter)
    {
        var projects = filter.Project is null ? access.Projects() : [access.Project(filter.Project)];
        var found = (from project in projects
                     from task in Tasks(project)
                     let info = Info(project, task)
                     where (!filter.Unfinished || Unfinished(task))
                         && (!filter.Own || info.QueuedBy?.Plugin == plugin)
                         && (filter.ChangedSince is not { } since || info.ChangedAt >= since)
                     orderby info.ChangedAt descending, info.Project, info.Id
                     select info with { Title = ActionReplies.OneLine(info.Title, MaxTitle) }).Take(MaxList + 1).ToList();
        return new TaskList { Tasks = [.. found.Take(MaxList)], More = found.Count > MaxList };
    }

    public TaskInfo? Get(string? project, string? id)
    {
        var at = access.Project(project);
        return new Store(at.Root, clock).Task(id ?? string.Empty) is { } task ? Info(at, task) with { Text = JsonRead.AsString(task[TaskKeys.Text]) } : null;
    }

    /// <summary>Queues a task of a plugin, or finds the unfinished one with its key.</summary>
    /// <param name="name">The name of the plugin, for the event of the queue.</param>
    /// <param name="limit">The largest number of unfinished tasks at the moment of the call.</param>
    /// <exception cref="PluginCallException">A field is wrong, the limit is reached, or the queue refused the task.</exception>
    public Task<QueuedTask> EnqueueAsync(string plugin, string name, NewTask task, Func<int> limit, CancellationToken cancellation)
    {
        var title = TitleOf(task.Title);
        var text = (task.Text ?? string.Empty).Trim();
        if (title.Length == 0 || text.Length is 0 or > MaxText)
        {
            throw PluginAccess.Failed(L($"нужны название и текст задачи до {MaxText} знаков", $"a task needs a title and a text up to {MaxText} characters"));
        }

        return QueueAsync(plugin, name, task.Key, task.Project, limit, store => (() => TaskIntake.NormalizeTask(
            new JsonObject { ["id"] = QueueIntake.TaskIdFor(store, title), ["title"] = title, ["text"] = text }, clock), null), cancellation);
    }

    /// <summary>
    /// Queues a task or a run of an agent, or finds the unfinished one with its key: they share the keys and the limit.
    /// </summary>
    /// <param name="work">
    /// After the key and the limit, outside the lock of the queue: the maker of the task, which runs under that lock, and the run
    /// of an agent. An <see cref="AiflowError"/> refuses.
    /// </param>
    /// <exception cref="PluginCallException">The key is wrong, the limit is reached, or the task is refused.</exception>
    public async Task<QueuedTask> QueueAsync(string plugin, string name, string? key, string? to, Func<int> limit,
        Func<Store, (Func<JsonObject> Task, AgentIntake? Run)> work, CancellationToken cancellation)
    {
        if (key is not { Length: > 0 and <= MaxKey })
        {
            throw PluginAccess.Failed(L($"ключ задачи — от 1 до {MaxKey} знаков", $"the key of a task has 1 to {MaxKey} characters"));
        }

        var gate = _queuing.GetOrAdd(plugin, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var open = (from project in access.Projects()
                        from t in Tasks(project)
                        where Unfinished(t)
                        let info = Info(project, t)
                        where info.QueuedBy?.Plugin == plugin
                        select info).ToList();
            if (open.FirstOrDefault(t => t.QueuedBy!.Key == key) is { } first)
            {
                return new QueuedTask { Project = first.Project, Id = first.Id };
            }

            if (limit() is var most && open.Count >= most)
            {
                throw new PluginCallException(PluginCallException.Limit, L($"у плагина уже {open.Count} незаконченных задач, разрешено не больше {most}",
                    $"the plugin has {open.Count} unfinished tasks already, at most {most} are allowed"));
            }

            var at = access.Project(to);
            var store = new Store(at.Root, clock);
            if (!store.Initialized)
            {
                throw PluginAccess.Failed(L($"в проекте {at.Name} нет aiflow", $"the project {at.Name} has no aiflow"));
            }

            var (make, run) = work(store);
            var queued = QueueIntake.Enqueue(new IntakeCall(store, () => [make()])
            {
                Source = L($"плагин {name}", $"plugin {name}"),
                QueuedBy = new JsonObject { ["plugin"] = plugin, ["key"] = key },
                Run = run,
            }, clock);
            access.Hurry(at.Root);
            return new QueuedTask { Project = at.Id, Id = queued.Ids[0], Created = true };
        }
        catch (AiflowError e)
        {
            throw PluginAccess.Failed(e.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The title of a new task or run: one line, cut.</summary>
    public static string TitleOf(string? title) => ActionReplies.OneLine(title ?? string.Empty, MaxTitle);

    public static string KindOf(JsonObject task) => JsonRead.AsString(task[TaskKeys.Kind]) ?? "task";

    /// <summary>The plugin that queued the task, and its key; null: not a plugin.</summary>
    public static TaskOrigin? OriginOf(JsonObject task) => task[TaskKeys.QueuedBy] is JsonObject by
        ? new TaskOrigin { Plugin = JsonRead.AsString(by["plugin"]) ?? string.Empty, Key = JsonRead.AsString(by["key"]) ?? string.Empty }
        : null;

    private List<JsonObject> Tasks(PluginProject project) => new Store(project.Root, clock).Tasks();

    private static bool Unfinished(JsonObject task) => !TaskStates.Terminal.Contains(JsonRead.AsString(task[TaskKeys.State]) ?? string.Empty);

    private static TaskInfo Info(PluginProject project, JsonObject task)
    {
        var created = Time.ParseIso(JsonRead.AsString(task[TaskKeys.CreatedAt]));
        return new TaskInfo
        {
            Project = project.Id,
            Id = JsonRead.Str(task[TaskKeys.Id]),
            Title = JsonRead.AsString(task[TaskKeys.Title]) ?? string.Empty,
            State = PluginStates.Of(JsonRead.AsString(task[TaskKeys.State])),
            Kind = KindOf(task),
            PullRequest = JsonRead.Int(task[TaskKeys.Pr]),
            CreatedAt = created,
            ChangedAt = Time.ParseIso(JsonRead.AsString(task[TaskKeys.StateAt])) ?? created,
            QueuedBy = OriginOf(task),
        };
    }
}

/// <summary>The notifications of the plugins: always under the name of the plugin, silent, and not many.</summary>
internal sealed class PluginNotices(PluginAccess access, string home, TimeProvider clock)
{
    private static readonly (int Most, TimeSpan In)[] Limits = [(5, TimeSpan.FromMinutes(1)), (30, TimeSpan.FromHours(1))];

    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _shown = new(StringComparer.Ordinal); // by the id of the plugin

    /// <exception cref="PluginCallException">A text is empty, there is no such project or task, or there were too many.</exception>
    public void Show(string plugin, string name, Notification notification)
    {
        var (title, text) = (Line(notification.Title), Line(notification.Text));
        if (title.Length == 0 || text.Length == 0)
        {
            throw PluginAccess.Failed(L("уведомлению нужны название и текст", "a notification needs a title and a text"));
        }

        var project = notification.Project is null ? null : access.Project(notification.Project);
        var store = project is null ? null : new Store(project.Root, clock);
        if (notification.Task is { } task && store?.Task(task) is null)
        {
            throw PluginAccess.Failed(L($"задачи {task} нет в проекте", $"the project has no task {task}"));
        }

        if (!JsonRead.Truthy((store?.Config() ?? Store.Defaults(home))["desktop_notify"]))
        {
            return; // the user does not want any
        }

        Count(plugin);
        var panel = access.Panel();
        var link = project is not null && notification.Task is not null && panel.Url.Length > 0
            ? PanelLinks.TaskOpenUrl(project.Id, notification.Task, panel.Url.TrimEnd('/') + "/", panel.AppLinks)
            : ToastTexts.Link(panel);
        // no tag: the notifications of aiflow about the task have it, and a new one takes the place of the old one
        access.Toasts.Add([new ToastItem($"aiflow · {name}", EventText.Short($"{title}: {text}"), link, [], Loud: false, Tag: null)]);
    }

    // one line, so that a text of a plugin is cut only by its length
    private static string Line(string? text) => ActionReplies.OneLine(text ?? string.Empty, 1000);

    private void Count(string plugin)
    {
        var shown = _shown.GetOrAdd(plugin, _ => []);
        var now = clock.GetUtcNow();
        lock (shown)
        {
            shown.RemoveAll(at => now - at >= Limits[^1].In);
            foreach (var (most, within) in Limits)
            {
                if (shown.Count(at => now - at < within) >= most)
                {
                    var minutes = (int)within.TotalMinutes;
                    throw new PluginCallException(PluginCallException.Limit, L($"уведомлений плагина не больше {most} за {minutes} мин.",
                        $"at most {most} notifications of a plugin in {minutes} min"));
                }
            }

            shown.Add(now);
        }
    }
}
