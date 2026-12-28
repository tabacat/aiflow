namespace Aiflow.Plugin.Events;

/// <summary>
/// What happened to the tasks of all projects (the right <c>events</c>). aiflow keeps the events also while the plugin does
/// not run, for 30 days. Read, handle, confirm: what is not confirmed comes again.
/// </summary>
public interface IEvents
{
    /// <summary>
    /// The events after the last confirmed one, the oldest first. Without any it waits up to 30 seconds and then answers with
    /// an empty list; call it again at once.
    /// </summary>
    /// <param name="max">The largest number of events, 1 to 500.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    Task<EventBatch> ReadAsync(int max = 100, CancellationToken cancellationToken = default);

    /// <summary>Everything up to this number is handled and never comes again.</summary>
    /// <param name="last"><see cref="EventBatch.Last"/>, or the number of an event.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task ConfirmAsync(long last, CancellationToken cancellationToken = default);
}

/// <summary>An answer of <see cref="IEvents.ReadAsync"/>.</summary>
public sealed record EventBatch
{
    /// <summary>The events, the oldest first.</summary>
    public IReadOnlyList<QueueEvent> Events { get; init; } = [];

    /// <summary>The number for <see cref="IEvents.ConfirmAsync"/> when all of <see cref="Events"/> are handled.</summary>
    public long Last { get; init; }

    /// <summary>
    /// Some events are lost, for example the plugin was off for more than 30 days: read the tasks themselves. The mark comes
    /// until <see cref="Last"/> is confirmed, also without events.
    /// </summary>
    public bool Missed { get; init; }
}

/// <summary>One event of a task.</summary>
public sealed record QueueEvent
{
    /// <summary>A later event has a larger number; the numbers have gaps.</summary>
    public long Number { get; init; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>One of <see cref="EventType"/>, or a value of a newer aiflow: ignore what you do not know.</summary>
    public string Type { get; init; } = string.Empty;

    /// <summary>The id of the project.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>The id of the task.</summary>
    public string Task { get; init; } = string.Empty;

    /// <summary>
    /// The kind of the task: <c>task</c> for a usual one, <c>agent</c> for a run of an agent of a plugin, or another one of the
    /// queue: ignore what you do not know. Null: an aiflow with the API 1.3 or older stored the event.
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>The plugin that queued the task; null: not a plugin.</summary>
    public EventOrigin? QueuedBy { get; init; }

    /// <summary>The number of the pull request of the task; null without one.</summary>
    public long? PullRequest { get; init; }

    /// <summary>The state before; null for a new task. The states are those of the contract <c>Aiflow.Plugin.Tasks</c>.</summary>
    public string? From { get; init; }

    /// <summary>The state after.</summary>
    public string? To { get; init; }

    /// <summary>One of <see cref="NeedsUserReason"/> for <see cref="EventType.NeedsUser"/>, else null.</summary>
    public string? Reason { get; init; }
}

/// <summary>The plugin that queued a task.</summary>
public sealed record EventOrigin
{
    /// <summary>The id of the plugin.</summary>
    public string Plugin { get; init; } = string.Empty;

    /// <summary>The key that the plugin gave to the task.</summary>
    public string Key { get; init; } = string.Empty;
}

/// <summary>The types of events. One change of a task can give several.</summary>
public static class EventType
{
    /// <summary>A new task.</summary>
    public const string Queued = "task.queued";

    /// <summary>The task has another state.</summary>
    public const string StateChanged = "task.state_changed";

    /// <summary>The task waits for the user.</summary>
    public const string NeedsUser = "task.needs_user";

    /// <summary>The task is merged, done or cancelled: <see cref="QueueEvent.To"/> says which.</summary>
    public const string Finished = "task.finished";
}

/// <summary>Why a task waits for the user.</summary>
public static class NeedsUserReason
{
    /// <summary>The task stopped and does not go on without the user.</summary>
    public const string Stopped = "stopped";

    /// <summary>The plan waits for the approval of the user.</summary>
    public const string Plan = "plan";
}
