namespace Aiflow.Plugin.Agents;

/// <summary>
/// The agents of the plugin (the right <c>agents</c>). They and their checks are declared in <c>agents</c> and <c>checks</c>
/// of <c>plugin.json</c>. A run of an agent is a task of the queue: it waits for its turn, and the user sees it on the board. A
/// failed call throws <c>PluginException</c>.
/// </summary>
public interface IAgents
{
    /// <summary>
    /// Queues a run of an agent. While a run or a task of this plugin with the same <see cref="NewRun.Key"/> is unfinished, in
    /// any project, the call changes nothing and returns that one: so repeat a call whose result you do not know. The run keeps
    /// the instructions, the schema and the tools of this moment, also after an update of the plugin.
    /// <para>It throws <c>PluginLimitException</c> when the plugin has as many unfinished tasks and runs as the user allows, and
    /// <c>PluginException</c> when a field is wrong or the run could not work: the user has not agreed to the agent, a tool or its
    /// plugin is not there, or no CLI of <c>runs_on</c> is ready. Nothing is queued then. The look at the CLIs can take some
    /// seconds.</para>
    /// </summary>
    /// <param name="run">What to run.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task<QueuedRun> RunAsync(NewRun run, CancellationToken cancellationToken = default);

    /// <summary>A run that this plugin started, or null when the task is not one.</summary>
    /// <param name="project">The id of the project; one that aiflow does not have is a failed call.</param>
    /// <param name="id">The id of the run.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    Task<RunInfo?> GetAsync(string project, string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the method of a check. Call it in <c>StartAsync</c>, one time for each declared check without a script on this
    /// system; a check that is left without a method is a failed start. Calls come at the same time from several threads, at most
    /// 8 of one plugin, and one check can run twice for the same result. An exception is a broken check: the run stops and waits
    /// for the user.
    /// <para>Throws <c>PluginException</c> when there is no such check, it is a script, it has a method already, or the plugin has
    /// started already.</para>
    /// </summary>
    /// <param name="name">The name in <c>plugin.json</c>.</param>
    /// <param name="handler">The token is cancelled when the time limit of the check is over or the plugin has to stop.</param>
    void OnCheck(string name, Func<CheckCall, CancellationToken, Task<CheckResult>> handler);
}

/// <summary>A run to queue.</summary>
public sealed record NewRun
{
    /// <summary>The id of the project.</summary>
    public required string Project { get; init; }

    /// <summary>The name of the agent in <c>plugin.json</c>.</summary>
    public required string Agent { get; init; }

    /// <summary>Your own name of the work, 1 to 200 characters. Runs and tasks of the plugin have their keys in common.</summary>
    public required string Key { get; init; }

    /// <summary>One line for the user; only its first 200 characters count. The id of the run comes from it.</summary>
    public required string Title { get; init; }

    /// <summary>What the agent gets beside its instructions, up to 100,000 characters.</summary>
    public string Input { get; init; } = string.Empty;

    /// <summary>
    /// The tools of this run, named as in <c>tools</c> of the agent. It can only leave some out; null: all, an empty list: none.
    /// </summary>
    public IReadOnlyList<string>? Tools { get; init; }
}

/// <summary>The run of a call.</summary>
public sealed record QueuedRun
{
    /// <summary>The id of its project.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>The id of the run, a task of the queue.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>False: the run or the task with this key was there already.</summary>
    public bool Created { get; init; }
}

/// <summary>A run of an agent.</summary>
public sealed record RunInfo
{
    /// <summary>The name of the agent.</summary>
    public string Agent { get; init; } = string.Empty;

    /// <summary>The key that the plugin gave to the run.</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>The title.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>One of <see cref="RunState"/>, or a value of a newer aiflow: ignore what you do not know.</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>The format of the result: <c>json</c>, <c>markdown</c> or <c>text</c>.</summary>
    public string Format { get; init; } = string.Empty;

    /// <summary>The result, up to 1 MB. Only in the state <see cref="RunState.Done"/>: before it a check can still refuse it.</summary>
    public string? Result { get; init; }

    /// <summary>
    /// How often the agent has tried: every failed attempt, also those before a retry of the user, and the accepted result.
    /// </summary>
    public int Attempts { get; init; }

    /// <summary>Why the run waits for the user. Only in the state <see cref="RunState.NeedsUser"/>.</summary>
    public string? StopReason { get; init; }
}

/// <summary>The states of a run.</summary>
public static class RunState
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

/// <summary>A call of a check.</summary>
public sealed record CheckCall
{
    /// <summary>The name of the check.</summary>
    public string Check { get; init; } = string.Empty;

    /// <summary><see cref="CheckPhase.Before"/> or <see cref="CheckPhase.After"/>.</summary>
    public string Phase { get; init; } = string.Empty;

    /// <summary>The input of the run, as the plugin gave it.</summary>
    public string Input { get; init; } = string.Empty;

    /// <summary>The format of the result: <c>json</c>, <c>markdown</c> or <c>text</c>.</summary>
    public string Format { get; init; } = string.Empty;

    /// <summary>The path of the file with the result; null before the work.</summary>
    public string? Result { get; init; }

    /// <summary>The run that is checked.</summary>
    public CheckContext Context { get; init; } = new();
}

/// <summary>When a check runs.</summary>
public static class CheckPhase
{
    /// <summary>Before the work of the agent: a refusal stops the run.</summary>
    public const string Before = "before";

    /// <summary>After the agent gave a result: a refusal gives the reason to the agent, which tries again.</summary>
    public const string After = "after";
}

/// <summary>The run that is checked. Each value can be missing.</summary>
public sealed record CheckContext
{
    /// <summary>The id of the project.</summary>
    public string? Project { get; init; }

    /// <summary>The folder of the project.</summary>
    public string? ProjectFolder { get; init; }

    /// <summary>The id of the run.</summary>
    public string? Task { get; init; }

    /// <summary>The folder where the agent works; before its first turn the folder of the project.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>The id of the plugin that has the agent.</summary>
    public string? Plugin { get; init; }

    /// <summary>The name of the agent.</summary>
    public string? Agent { get; init; }
}

/// <summary>The answer of a check.</summary>
public sealed record CheckResult
{
    /// <summary>The run may start, or its result is good.</summary>
    public bool Passed { get; init; }

    /// <summary>Why not, for the agent or the user. After 4000 characters it is cut.</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>All is well.</summary>
    public static CheckResult Pass() => new() { Passed = true };

    /// <summary>A refusal with its reason: the agent can correct its result.</summary>
    public static CheckResult Refuse(string reason) => new() { Reason = reason };
}
