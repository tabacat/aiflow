using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents.Shared;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Tab;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;

namespace RecurringTasks.Tests;

/// <summary>The plugin with a false clock (UTC) and a false aiflow with the project <c>webshop</c>, in a temporary folder.</summary>
internal sealed class Bench : TimeProvider, IDisposable
{
    public const string Project = "webshop";

    public Bench()
    {
        Start();
    }

    public string Folder { get; } = Directory.CreateTempSubdirectory("recurring-").FullName;

    public string FilePath => Path.Combine(Folder, "recurring.json");

    /// <summary>A Tuesday.</summary>
    public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 8, 0, 0, TimeSpan.Zero);

    public FakeAiflow Aiflow { get; } = new();

    public RecordStore Records { get; private set; } = null!;

    public Runner Runner { get; private set; } = null!;

    private Requests Requests { get; set; } = null!;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => Now;

    /// <summary>The plugin starts, or starts again with what is in the file.</summary>
    public void Start()
    {
        Runner?.Dispose();
        Aiflow.Clock = this;
        Records = new RecordStore(Folder);
        Runner = new Runner(Records, Aiflow, Aiflow, Aiflow, Aiflow, Aiflow, this);
        Requests = new Requests(Records, Runner, Aiflow, Aiflow, this);
    }

    public void Dispose()
    {
        Runner.Dispose();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(Folder))
                {
                    Directory.Delete(Folder, recursive: true);
                }

                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2)
                {
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }
    }

    /// <summary>The status and the JSON of an answer for the page.</summary>
    public async Task<(int Status, JsonNode? Json)> AskAsync(string method, string path, object? body = null)
    {
        var answer = await Requests.AnswerAsync(new TabRequest
        {
            Method = method,
            Path = path,
            Body = body is string text ? Encoding.UTF8.GetBytes(text) : JsonSerializer.SerializeToUtf8Bytes(body),
        }, CancellationToken.None);
        return (answer.Status, answer.Body.IsEmpty ? null : JsonNode.Parse(answer.Body.Span));
    }

    /// <summary>What the form of the page sends; by default a run each day at 09:00.</summary>
    public static JsonObject Form(string cron = "0 9 * * *", string name = "Update the libraries", string project = Project) => new()
    {
        ["name"] = name,
        ["project"] = project,
        ["text"] = "Update them all.",
        ["schedule"] = new JsonObject { ["kind"] = "cron", ["cron"] = cron },
    };

    /// <summary>The same for the agent of <see cref="FakeAiflow.Agents"/>, or for another one of its plugin.</summary>
    public static JsonObject AgentForm(string text = "", string agent = "reader")
    {
        var form = Form();
        form["run"] = "agent";
        form["agent"] = new JsonObject { ["plugin"] = "acme", ["name"] = agent };
        form["text"] = text;
        return form;
    }

    public Task<string> AddAsync(string cron = "0 9 * * *") => AddAsync(Form(cron));

    public async Task<string> AddAsync(JsonObject form)
    {
        var (status, json) = await AskAsync("POST", "records", form);
        Assert.Equal(201, status);
        return (string)json!["record"]!["id"]!;
    }

    public Task LookAsync() => Runner.LookAsync(CancellationToken.None);

    /// <summary>The time of this day in January 2030, then one look.</summary>
    public Task LookAtAsync(int day, string time)
    {
        Now = new DateTimeOffset(DateTime.ParseExact($"2030-01-{day:00} {time}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), TimeSpan.Zero);
        return LookAsync();
    }
}

/// <summary>What aiflow does with the calls, as the contracts promise it.</summary>
internal sealed class FakeAiflow : IProjects, ITasks, ITaskQueue, ISharedAgents, IPluginLog
{
    public Bench Clock { get; set; } = null!;

    public List<string> Known { get; } = [Bench.Project];

    public List<TaskInfo> Tasks { get; } = [];

    public List<NewTask> Asked { get; } = [];

    public List<SharedAgent> Agents { get; } = [new SharedAgent { Plugin = "acme", PluginName = "Acme", Name = "reader", Title = "Reader", Access = "read" }];

    public List<NewSharedRun> Runs { get; } = [];

    /// <summary>What a read of a result gives.</summary>
    public Func<string?> Result { get; set; } = () => null;

    public List<string> Log { get; } = [];

    /// <summary>What happens in a call: before the task is there, and after it.</summary>
    public Action? Before { get; set; }

    public Action? After { get; set; }

    /// <summary>What happens while the plugin reads the list of its tasks.</summary>
    public Action? Listing { get; set; }

    public void Set(int index, string state, long? pr = null) =>
        Tasks[index] = Tasks[index] with { State = state, PullRequest = pr, ChangedAt = Clock.Now };

    public Task<IReadOnlyList<ProjectInfo>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProjectInfo>>([.. Known.Select(id => new ProjectInfo { Id = id, Name = id })]);

    public Task<TaskList> ListAsync(TaskFilter? filter = null, CancellationToken cancellationToken = default)
    {
        Assert.True(filter is { Own: true });
        Listing?.Invoke();
        return Task.FromResult(new TaskList
        {
            Tasks = [.. Tasks.Where(t => Known.Contains(t.Project) && (!filter.Unfinished || Unfinished(t)) && !(t.ChangedAt < filter.ChangedSince))],
        });
    }

    public Task<TaskInfo?> GetAsync(string project, string id, CancellationToken cancellationToken = default) => Known.Contains(project)
        ? Task.FromResult(Tasks.FirstOrDefault(t => t.Project == project && t.Id == id))
        : throw new PluginException($"aiflow has no project {project}");

    public Task<QueuedTask> EnqueueAsync(NewTask task, CancellationToken cancellationToken = default)
    {
        Asked.Add(task);
        var (id, created) = Queue(task.Project, task.Key, task.Title, null); // no kind: as an aiflow that has none
        return Task.FromResult(new QueuedTask { Project = task.Project, Id = id, Created = created });
    }

    Task<IReadOnlyList<SharedAgent>> ISharedAgents.ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SharedAgent>>([.. Agents]);

    public Task<string?> ProblemAsync(string plugin, string agent, CancellationToken cancellationToken = default) =>
        Task.FromResult(Agents.FirstOrDefault(a => (a.Plugin, a.Name) == (plugin, agent)) is { } there ? there.Problem : $"{plugin} has no agent {agent}");

    public Task<QueuedSharedRun> RunAsync(NewSharedRun run, CancellationToken cancellationToken = default)
    {
        Runs.Add(run);
        var (id, created) = Queue(run.Project, run.Key, run.Title, "agent");
        return Task.FromResult(new QueuedSharedRun { Project = run.Project, Id = id, Created = created });
    }

    Task<SharedRunInfo?> ISharedAgents.GetAsync(string project, string id, CancellationToken cancellationToken) =>
        Task.FromResult<SharedRunInfo?>(new SharedRunInfo { State = SharedRunState.Done, Result = Result() });

    private (string Id, bool Created) Queue(string project, string key, string title, string? kind)
    {
        Before?.Invoke();
        if (Tasks.FirstOrDefault(t => Unfinished(t) && t.QueuedBy!.Key == key) is { } there)
        {
            return (there.Id, false);
        }

        var id = $"task-{Tasks.Count + 1}";
        Tasks.Add(new TaskInfo
        {
            Project = project,
            Id = id,
            Title = title,
            Kind = kind,
            State = TaskState.Queued,
            CreatedAt = Clock.Now,
            ChangedAt = Clock.Now,
            QueuedBy = new TaskOrigin { Plugin = "recurring-tasks", Key = key },
        });
        After?.Invoke();
        return (id, true);
    }

    public void Info(string message) => Log.Add(message);

    public void Warning(string message) => Log.Add(message);

    public void Error(string message, Exception? exception = null) => Log.Add(message);

    private static bool Unfinished(TaskInfo task) => task.State is not (TaskState.Merged or TaskState.Done or TaskState.Cancelled);
}
