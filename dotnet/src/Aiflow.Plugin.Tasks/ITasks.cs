namespace Aiflow.Plugin.Tasks;

/// <summary>The tasks of the queue (the right <c>tasks.read</c>). A failed call throws <c>PluginException</c>.</summary>
public interface ITasks
{
    /// <summary>The tasks of all projects or of those that <paramref name="filter"/> leaves, the newest change first, without their texts.</summary>
    Task<TaskList> ListAsync(TaskFilter? filter = null, CancellationToken cancellationToken = default);

    /// <summary>A task with its text, or null when there is none.</summary>
    /// <param name="project">The id of the project.</param>
    /// <param name="id">The id of the task.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task<TaskInfo?> GetAsync(string project, string id, CancellationToken cancellationToken = default);
}

/// <summary>Which tasks to list; without a field it leaves all.</summary>
public sealed record TaskFilter
{
    /// <summary>Only the project with this id.</summary>
    public string? Project { get; init; }

    /// <summary>Only tasks that are not merged, done or cancelled.</summary>
    public bool Unfinished { get; init; }

    /// <summary>Only tasks that this plugin queued.</summary>
    public bool Own { get; init; }

    /// <summary>Only tasks whose state changed at this time or later.</summary>
    public DateTimeOffset? ChangedSince { get; init; }
}

/// <summary>An answer of <see cref="ITasks.ListAsync"/>.</summary>
public sealed record TaskList
{
    /// <summary>At most 500 tasks.</summary>
    public IReadOnlyList<TaskInfo> Tasks { get; init; } = [];

    /// <summary>There are more tasks than the list has: use a filter.</summary>
    public bool More { get; init; }
}

/// <summary>A task of the queue.</summary>
public sealed record TaskInfo
{
    /// <summary>The id of its project.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>The id of the task in its project.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>The title, in a list at most 200 characters.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>One of <see cref="TaskState"/>, or a value of a newer aiflow: ignore what you do not know.</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>
    /// The kind: <c>task</c> for a usual task, <c>agent</c> for a run of an agent of a plugin, or another one of the queue: ignore
    /// what you do not know. Null: an aiflow with the API 1.3 or older.
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>The number of its pull request; null without one.</summary>
    public long? PullRequest { get; init; }

    /// <summary>When it was queued.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>When its state changed last.</summary>
    public DateTimeOffset? ChangedAt { get; init; }

    /// <summary>The plugin that queued it; null: not a plugin.</summary>
    public TaskOrigin? QueuedBy { get; init; }

    /// <summary>The text of the task; null in a list.</summary>
    public string? Text { get; init; }
}

/// <summary>The plugin that queued a task.</summary>
public sealed record TaskOrigin
{
    /// <summary>The id of the plugin.</summary>
    public string Plugin { get; init; } = string.Empty;

    /// <summary>The key that the plugin gave to the task.</summary>
    public string Key { get; init; } = string.Empty;
}

/// <summary>The states of a task.</summary>
public static class TaskState
{
    /// <summary>It waits for its turn.</summary>
    public const string Queued = "queued";

    /// <summary>An agent plans it.</summary>
    public const string Planning = "planning";

    /// <summary>The plan is ready and waits for its approval.</summary>
    public const string PlanReview = "plan_review";

    /// <summary>The plan is approved, the work has not begun.</summary>
    public const string Approved = "approved";

    /// <summary>An agent works on it.</summary>
    public const string Working = "working";

    /// <summary>The work is done, the review goes on or is next.</summary>
    public const string Review = "review";

    /// <summary>It stopped and waits for the user.</summary>
    public const string NeedsUser = "needs_user";

    /// <summary>A question or a talk has its answer.</summary>
    public const string Answered = "answered";

    /// <summary>Finished: the pull request is merged.</summary>
    public const string Merged = "merged";

    /// <summary>Finished without a merge.</summary>
    public const string Done = "done";

    /// <summary>The user cancelled it.</summary>
    public const string Cancelled = "cancelled";
}
