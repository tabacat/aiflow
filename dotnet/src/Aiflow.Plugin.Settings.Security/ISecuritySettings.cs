namespace Aiflow.Plugin.Settings.Security;

/// <summary>
/// The rules of approval, merge and protected paths of a project (the critical right <c>settings.security</c>). Other settings
/// and the defaults for all projects are not here.
/// </summary>
public interface ISecuritySettings
{
    /// <summary>The settings of a project as they are now.</summary>
    Task<SecurityState> GetAsync(string project, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the settings in one write. One wrong value refuses the whole call with <c>PluginException</c>, and so does a
    /// change of the settings since <paramref name="version"/>.
    /// </summary>
    /// <param name="project">The id of the project.</param>
    /// <param name="version">The <see cref="SecurityState.Version"/> that you have seen.</param>
    /// <param name="changes">The new values; a field that is null does not change.</param>
    /// <param name="reset">The keys that go back to the default, for example <c>max_rounds</c>.</param>
    /// <param name="cancellationToken">Ends the wait for the answer, not the change.</param>
    /// <returns>The settings after the change.</returns>
    Task<SecurityState> ChangeAsync(string project, string version, SecurityChanges changes, IReadOnlyList<string>? reset = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Turns automatic approval of one task on or off: with it aiflow approves its plans, and its agents decide their questions
    /// and get the protected paths that they ask for. The queue applies it at its next pass. <c>PluginException</c> for a
    /// finished task, a goal and an interactive session.
    /// </summary>
    Task SetAutoApprovalAsync(string project, string task, bool on, CancellationToken cancellationToken = default);
}

/// <summary>The settings of a project.</summary>
public sealed record SecurityState
{
    /// <summary>The version of the values. Compare it only for equality.</summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>The values that apply: those of the project, else the defaults.</summary>
    public SecurityValues Values { get; init; } = new();

    /// <summary>The keys that the project sets itself, for example <c>max_rounds</c>.</summary>
    public IReadOnlyList<string> OwnKeys { get; init; } = [];
}

/// <summary>The values that apply in a project. The key of a field is its name in lower case with underscores.</summary>
public sealed record SecurityValues
{
    /// <summary>The files that a task changes only with a permission.</summary>
    public IReadOnlyList<string> ProtectedPaths { get; init; } = [];

    /// <summary>The protected paths that aiflow does not allow by itself.</summary>
    public IReadOnlyList<string> GoalKeepPaths { get; init; } = [];

    /// <summary>aiflow approves the plans of the tasks of a goal.</summary>
    public bool GoalAutoApprove { get; init; }

    /// <summary>The review of the plans: <c>advisory</c> or <c>off</c>.</summary>
    public string PlanCheck { get; init; } = string.Empty;

    /// <summary>Who writes the review on GitHub: <c>self</c> or <c>bot</c>.</summary>
    public string ReviewIdentity { get; init; } = string.Empty;

    /// <summary>Whether the merge needs CI: <c>auto</c>, <c>true</c> or <c>false</c>.</summary>
    public string RequireCi { get; init; } = string.Empty;

    /// <summary>How many minutes an approved PR may wait for its merge before the user is called.</summary>
    public long MergeWaitMinutes { get; init; }

    /// <summary>The next merge waits for the workflows of the last one.</summary>
    public bool WaitWorkflows { get; init; }

    /// <summary>The largest number of review rounds.</summary>
    public long MaxRounds { get; init; }

    /// <summary>In how many first rounds a small finding holds the approval.</summary>
    public long NitRounds { get; init; }
}

/// <summary>New values; a field that is null does not change. The fields are those of <see cref="SecurityValues"/>.</summary>
public sealed record SecurityChanges
{
    /// <inheritdoc cref="SecurityValues.ProtectedPaths"/>
    public IReadOnlyList<string>? ProtectedPaths { get; init; }

    /// <inheritdoc cref="SecurityValues.GoalKeepPaths"/>
    public IReadOnlyList<string>? GoalKeepPaths { get; init; }

    /// <inheritdoc cref="SecurityValues.GoalAutoApprove"/>
    public bool? GoalAutoApprove { get; init; }

    /// <inheritdoc cref="SecurityValues.PlanCheck"/>
    public string? PlanCheck { get; init; }

    /// <inheritdoc cref="SecurityValues.ReviewIdentity"/>
    public string? ReviewIdentity { get; init; }

    /// <inheritdoc cref="SecurityValues.RequireCi"/>
    public string? RequireCi { get; init; }

    /// <inheritdoc cref="SecurityValues.MergeWaitMinutes"/>
    public long? MergeWaitMinutes { get; init; }

    /// <inheritdoc cref="SecurityValues.WaitWorkflows"/>
    public bool? WaitWorkflows { get; init; }

    /// <inheritdoc cref="SecurityValues.MaxRounds"/>
    public long? MaxRounds { get; init; }

    /// <inheritdoc cref="SecurityValues.NitRounds"/>
    public long? NitRounds { get; init; }
}
