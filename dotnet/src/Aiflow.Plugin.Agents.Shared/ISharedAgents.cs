namespace Aiflow.Plugin.Agents.Shared;

/// <summary>
/// The agents that this plugin can start (the right <c>agents.shared</c>): its own ones and those of other plugins that have
/// <c>shared</c> in their <c>plugin.json</c>. An agent works with the instructions, the access, the tools and the checks of
/// <b>its</b> plugin; the one that starts it gives only the project, a title and an input. A run is a task of the queue: it waits
/// for its turn, and the user sees it on the board. A failed call throws <c>PluginException</c>.
/// </summary>
public interface ISharedAgents
{
    /// <summary>
    /// The own agents and the shared ones of every installed plugin, also of one that is off. The look at the CLIs can take some
    /// seconds.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task<IReadOnlyList<SharedAgent>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Why an agent cannot start now, in the language of aiflow, or null when it can. It answers for any two names, also of an
    /// agent that <see cref="ListAsync"/> does not have: the plugin is not installed, it has no such agent, or the agent is closed
    /// to other plugins. A start is refused with the same words.
    /// </summary>
    /// <param name="plugin">The id of the plugin that has the agent.</param>
    /// <param name="agent">The name of the agent.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task<string?> ProblemAsync(string plugin, string agent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues a run of an agent. While a run or a task of this plugin with the same <see cref="NewSharedRun.Key"/> is unfinished,
    /// in any project, the call changes nothing and returns that one: so repeat a call whose result you do not know. The run keeps
    /// the instructions, the schema and the tools of this moment, and goes on when the agent is closed later.
    /// <para>It throws <c>PluginLimitException</c> when this plugin has as many unfinished tasks and runs as the user allows, and
    /// <c>PluginException</c> when a field is wrong or the agent cannot start (<see cref="ProblemAsync"/>). Nothing is queued
    /// then.</para>
    /// </summary>
    /// <param name="run">What to run.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task<QueuedSharedRun> RunAsync(NewSharedRun run, CancellationToken cancellationToken = default);

    /// <summary>A run that this plugin started, or null when the task is not one. Runs that others started are not given.</summary>
    /// <param name="project">The id of the project; one that aiflow does not have is a failed call.</param>
    /// <param name="id">The id of the run.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task<SharedRunInfo?> GetAsync(string project, string id, CancellationToken cancellationToken = default);
}

/// <summary>An agent that this plugin can start.</summary>
public sealed record SharedAgent
{
    /// <summary>The id of the plugin that has it.</summary>
    public string Plugin { get; init; } = string.Empty;

    /// <summary>The name of that plugin in the language of aiflow.</summary>
    public string PluginName { get; init; } = string.Empty;

    /// <summary>The name of the agent in its <c>plugin.json</c>.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The title for the user, in the language of aiflow.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>What it does, for the user, in the language of aiflow.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary><c>read</c>: it only reads; <c>write</c>: it can write and run programs.</summary>
    public string Access { get; init; } = string.Empty;

    /// <summary>Why it cannot start now, in the language of aiflow; null: it can.</summary>
    public string? Problem { get; init; }
}

/// <summary>A run to queue.</summary>
public sealed record NewSharedRun
{
    /// <summary>The id of the project.</summary>
    public required string Project { get; init; }

    /// <summary>The id of the plugin that has the agent.</summary>
    public required string Plugin { get; init; }

    /// <summary>The name of the agent.</summary>
    public required string Agent { get; init; }

    /// <summary>Your own name of the work, 1 to 200 characters. Runs and tasks of this plugin have their keys in common.</summary>
    public required string Key { get; init; }

    /// <summary>One line for the user; only its first 200 characters count. The id of the run comes from it.</summary>
    public required string Title { get; init; }

    /// <summary>What the agent gets beside its instructions, up to 100,000 characters. It may be empty.</summary>
    public string Input { get; init; } = string.Empty;
}

/// <summary>The run of a call.</summary>
public sealed record QueuedSharedRun
{
    /// <summary>The id of its project.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>The id of the run, a task of the queue.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>False: the run or the task with this key was there already.</summary>
    public bool Created { get; init; }
}

/// <summary>A run that this plugin started.</summary>
public sealed record SharedRunInfo
{
    /// <summary>The id of the plugin that has the agent.</summary>
    public string Plugin { get; init; } = string.Empty;

    /// <summary>The name of the agent.</summary>
    public string Agent { get; init; } = string.Empty;

    /// <summary>The key that this plugin gave to the run.</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>The title.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>One of <see cref="SharedRunState"/>, or a value of a newer aiflow: ignore what you do not know.</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>The format of the result: <c>json</c>, <c>markdown</c> or <c>text</c>.</summary>
    public string Format { get; init; } = string.Empty;

    /// <summary>The result, up to 1 MB. Only in the state <see cref="SharedRunState.Done"/>.</summary>
    public string? Result { get; init; }

    /// <summary>
    /// How often the agent has tried: every failed attempt, also those before a retry of the user, and the accepted result.
    /// </summary>
    public int Attempts { get; init; }

    /// <summary>Why the run waits for the user. Only in the state <see cref="SharedRunState.NeedsUser"/>.</summary>
    public string? StopReason { get; init; }
}

/// <summary>The states of a run.</summary>
public static class SharedRunState
{
    /// <summary>It waits for its turn.</summary>
    public const string Queued = "queued";

    /// <summary>The agent works, or a check does.</summary>
    public const string Working = "working";

    /// <summary>It stopped and waits for the user.</summary>
    public const string NeedsUser = "needs_user";

    /// <summary>Finished: the result is there.</summary>
    public const string Done = "done";

    /// <summary>The user cancelled it.</summary>
    public const string Cancelled = "cancelled";
}
