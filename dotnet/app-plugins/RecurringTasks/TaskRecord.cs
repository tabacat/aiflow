using System.Text.Json.Serialization;
using Aiflow.Plugin.Tasks;

namespace RecurringTasks;

/// <summary>A recurring task. It never changes itself: each change is a new record.</summary>
internal sealed record TaskRecord
{
    public const int MaxName = 200;
    public const int MaxText = 20_000;

    /// <summary>The value of <see cref="What"/> for a usual task.</summary>
    public const string Task = "task";

    /// <summary>The value of <see cref="What"/> for the agent <see cref="Agent"/>; also the kind of its tasks in aiflow.</summary>
    public const string AgentRun = "agent";

    private const int MaxRuns = 50;

    /// <summary>Random, never used again: the keys of its tasks begin with it.</summary>
    public required string Id { get; init; }

    /// <summary>One line, the title of each task.</summary>
    public required string Name { get; init; }

    public required string Project { get; init; }

    /// <summary>The text of the task, or the input of the agent, which can be empty.</summary>
    public required string Text { get; init; }

    public required Schedule Schedule { get; init; }

    public bool Paused { get; init; }

    /// <summary>What it starts. A record with another value is of a newer version: it is shown and never started.</summary>
    [JsonPropertyName("run")]
    public string What { get; init; } = Task;

    /// <summary>The agent of <see cref="AgentRun"/>. Null there: nobody has chosen one, and the record waits.</summary>
    public AgentName? Agent { get; init; }

    /// <summary>This version can start it.</summary>
    [JsonIgnore]
    public bool Startable => What is Task or AgentRun;

    /// <summary>The runs up to this moment are accounted for.</summary>
    public DateTimeOffset Since { get; init; }

    /// <summary>The number of the last run, also of one that is not in <see cref="Runs"/> any more: numbers are not used again.</summary>
    public int Last { get; init; }

    /// <summary>The last runs, the oldest first.</summary>
    public IReadOnlyList<TaskRun> Runs { get; init; } = [];

    /// <summary>The run that is saved and has no task yet.</summary>
    [JsonIgnore]
    public TaskRun? Pending => Runs.LastOrDefault(r => r.Waits);

    /// <summary>The first run that is due at <paramref name="now"/>, or null.</summary>
    public DateTimeOffset? Due(DateTimeOffset now, TimeZoneInfo zone) =>
        !Paused && Startable && Schedule.Next(Since, zone) is { } next && next <= now ? next : null;

    public string KeyOf(TaskRun run) => $"{Id}-{run.Number}";

    /// <summary>The number of the run that queued this task, or null: another record did.</summary>
    public int? NumberOf(TaskInfo task) =>
        task.QueuedBy?.Key.Split('-') is [var id, var number] && id == Id && int.TryParse(number, out var n) ? n : null;

    /// <summary>With this run in the place of the one with its number, or added; the same record when nothing changes.</summary>
    public TaskRecord With(TaskRun run)
    {
        var old = Runs.FirstOrDefault(r => r.Number == run.Number);
        if (old == run || (old is null && Runs.Count == MaxRuns && run.Number < Runs[0].Number))
        {
            return this;
        }

        return this with { Runs = [.. Runs.Where(r => r != old).Append(run).OrderBy(r => r.Number).TakeLast(MaxRuns)], Last = Math.Max(Last, run.Number) };
    }
}

/// <summary>An agent: the id of its plugin and its name there.</summary>
internal sealed record AgentName(string Plugin, string Name);

/// <summary>One run of a record, with its task when it is queued.</summary>
internal sealed record TaskRun
{
    public const string BySchedule = "schedule";
    public const string Missed = "missed";
    public const string Manual = "manual";

    /// <summary>The state of a run whose task is gone from its project.</summary>
    public const string NotFound = "not_found";

    private const int MaxResult = 300;

    private static readonly int[] RetryMinutes = [1, 2, 5, 15];

    public required int Number { get; init; }

    public DateTimeOffset Planned { get; init; }

    public string Reason { get; init; } = BySchedule;

    /// <summary>When it was saved: its task is not older.</summary>
    public DateTimeOffset At { get; init; }

    public string? Project { get; init; }

    public string? Task { get; init; }

    /// <summary>What its task is, as aiflow says it. Null: it has none yet, or a version without agents wrote it.</summary>
    public string? Kind { get; init; }

    public DateTimeOffset? QueuedAt { get; init; }

    /// <summary>A <see cref="TaskState"/>, <see cref="NotFound"/>, or null without a task.</summary>
    public string? State { get; init; }

    public long? PullRequest { get; init; }

    public DateTimeOffset? Ended { get; init; }

    /// <summary>The beginning of what an agent gave; null: not read yet, empty: there is nothing.</summary>
    public string? Result { get; init; }

    /// <summary>How many times aiflow did not take the task, when the last time and why.</summary>
    public int Tries { get; init; }

    public DateTimeOffset? TriedAt { get; init; }

    public string? Error { get; init; }

    [JsonIgnore]
    public bool Waits => Task is null && Ended is null;

    /// <summary>The agent is done and its result is not read yet.</summary>
    [JsonIgnore]
    public bool WantsResult => this is { Kind: TaskRecord.AgentRun, State: TaskState.Done, Result: null };

    /// <summary>With the beginning of this result.</summary>
    public TaskRun WithResult(string? text)
    {
        var all = (text ?? string.Empty).Trim();
        return this with { Result = all.Length <= MaxResult ? all : all[..(char.IsHighSurrogate(all[MaxResult - 1]) ? MaxResult - 1 : MaxResult)] };
    }

    /// <summary>The time for another try has come, or the clock went back.</summary>
    public bool Retries(DateTimeOffset now) =>
        TriedAt is not { } tried || now < tried || now >= tried.AddMinutes(RetryMinutes[Math.Clamp(Tries, 1, RetryMinutes.Length) - 1]);

    /// <summary>With what aiflow says about its task. A state of a newer aiflow counts as unfinished.</summary>
    public TaskRun Of(TaskInfo task, DateTimeOffset now) => this with
    {
        Project = task.Project,
        Task = task.Id,
        QueuedAt = QueuedAt ?? task.CreatedAt ?? now,
        State = task.State,
        Kind = task.Kind ?? TaskRecord.Task,
        Result = task.State == TaskState.Done ? Result : null, // the user can open it again
        PullRequest = task.PullRequest,
        Ended = task.State is TaskState.Merged or TaskState.Done or TaskState.Cancelled ? Ended ?? task.ChangedAt ?? now : null,
        Tries = 0,
        TriedAt = null,
        Error = null,
    };
}
