namespace Aiflow.Plugin.Tasks.Create;

/// <summary>New tasks for the queue (the right <c>tasks.create</c>).</summary>
public interface ITaskQueue
{
    /// <summary>
    /// Queues a usual task: its plan and its merge follow the rules of the project. While a task with the same
    /// <see cref="NewTask.Key"/> is unfinished, in any project, the call changes nothing and returns that task: so repeat a
    /// call whose result you do not know. It throws <c>PluginLimitException</c> when the plugin has as many unfinished tasks as
    /// the user allows, and <c>PluginException</c> for an unknown project, a wrong field or a busy queue.
    /// </summary>
    Task<QueuedTask> EnqueueAsync(NewTask task, CancellationToken cancellationToken = default);
}

/// <summary>A task to queue.</summary>
public sealed record NewTask
{
    /// <summary>The id of the project.</summary>
    public required string Project { get; init; }

    /// <summary>Your own name of the work, 1 to 200 characters, for example the address of a ticket.</summary>
    public required string Key { get; init; }

    /// <summary>One line; only its first 200 characters count. The id of the task comes from it.</summary>
    public required string Title { get; init; }

    /// <summary>What to do, 1 to 20000 characters.</summary>
    public required string Text { get; init; }
}

/// <summary>The task of a call.</summary>
public sealed record QueuedTask
{
    /// <summary>The id of its project.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>The id of the task.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>False: the task with this key was there already.</summary>
    public bool Created { get; init; }
}
