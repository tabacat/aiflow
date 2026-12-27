namespace Aiflow.Plugin.Paths.Allow;

/// <summary>Allows tasks to change protected paths, in place of the user (the critical right <c>paths.allow</c>).</summary>
public interface IProtectedPaths
{
    /// <summary>The tasks that ask for protected paths now, of one project or of all.</summary>
    Task<IReadOnlyList<PathRequest>> ListAsync(string? project = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Allows paths that the task asks for at this moment; any other path refuses the whole call with <c>PluginException</c>. A
    /// path that is allowed already changes nothing. A task that stopped for its paths goes on when it has all of them; a task
    /// that stopped for another cause still waits.
    /// </summary>
    /// <param name="project">The id of the project.</param>
    /// <param name="task">The id of the task.</param>
    /// <param name="paths">1 to 20 of <see cref="PathRequest.Paths"/>.</param>
    /// <param name="cancellationToken">Ends the wait for the answer, not the permission.</param>
    Task<PathPermission> AllowAsync(string project, string task, IReadOnlyList<string> paths, CancellationToken cancellationToken = default);
}

/// <summary>A task that asks for protected paths.</summary>
public sealed record PathRequest
{
    /// <summary>The id of the project.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>The id of the task.</summary>
    public string Task { get; init; } = string.Empty;

    /// <summary>The title of the task.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>The number of its PR, if there is one.</summary>
    public long? PullRequest { get; init; }

    /// <summary>The files and patterns, from the root of the repository.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];
}

/// <summary>What happened to a permission.</summary>
public sealed record PathPermission
{
    /// <summary>The paths that were not allowed before.</summary>
    public IReadOnlyList<string> Added { get; init; } = [];

    /// <summary>
    /// The queue is busy and gives the permission after its pass, with all checks again. A refusal then is only a line of the
    /// queue journal: read the list again.
    /// </summary>
    public bool Queued { get; init; }
}
