using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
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
        Runner = new Runner(Records, Aiflow, Aiflow, Aiflow, Aiflow, this);
        Requests = new Requests(Records, Runner, Aiflow, this);
    }

    public void Dispose()
    {
        Runner.Dispose();
        Directory.Delete(Folder, recursive: true);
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

    public async Task<string> AddAsync(string cron = "0 9 * * *")
    {
        var (status, json) = await AskAsync("POST", "records", Form(cron));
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
internal sealed class FakeAiflow : IProjects, ITasks, ITaskQueue, IPluginLog
{
    public Bench Clock { get; set; } = null!;

    public List<string> Known { get; } = [Bench.Project];

    public List<TaskInfo> Tasks { get; } = [];

    public List<NewTask> Asked { get; } = [];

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
        Before?.Invoke();
        if (Tasks.FirstOrDefault(t => Unfinished(t) && t.QueuedBy!.Key == task.Key) is { } there)
        {
            return Task.FromResult(new QueuedTask { Project = there.Project, Id = there.Id });
        }

        var id = $"task-{Tasks.Count + 1}";
        Tasks.Add(new TaskInfo
        {
            Project = task.Project,
            Id = id,
            Title = task.Title,
            State = TaskState.Queued,
            CreatedAt = Clock.Now,
            ChangedAt = Clock.Now,
            QueuedBy = new TaskOrigin { Plugin = "recurring-tasks", Key = task.Key },
        });
        After?.Invoke();
        return Task.FromResult(new QueuedTask { Project = task.Project, Id = id, Created = true });
    }

    public void Info(string message) => Log.Add(message);

    public void Warning(string message) => Log.Add(message);

    public void Error(string message, Exception? exception = null) => Log.Add(message);

    private static bool Unfinished(TaskInfo task) => task.State is not (TaskState.Merged or TaskState.Done or TaskState.Cancelled);
}
