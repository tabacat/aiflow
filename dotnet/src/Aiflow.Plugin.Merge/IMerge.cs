namespace Aiflow.Plugin.Merge;

/// <summary>Brings a PR that stopped at the review or the merge to the merge (the critical right <c>merge</c>).</summary>
public interface IMerge
{
    /// <summary>
    /// How far the PR of the task is from the merge. The commit is read from GitHub at the call; <c>PluginException</c> when
    /// GitHub does not answer.
    /// </summary>
    Task<MergeInfo> GetAsync(string project, string task, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a stopped task on to the review and the merge, as the button "Retry" does. It does not merge: CI, the verdict of
    /// the review, the order of the PRs, a pause and requested changes work as always. It changes nothing for a task that is on
    /// its way. It throws <c>PluginException</c> when the PR has another commit or a request is not possible, and
    /// <c>PluginLimitException</c> after 3 requests of plugins for one task, until the user retries the task.
    /// </summary>
    /// <param name="project">The id of the project.</param>
    /// <param name="task">The id of the task.</param>
    /// <param name="commit">The <see cref="MergeInfo.Commit"/> that you have seen.</param>
    /// <param name="cancellationToken">Ends the wait for the answer, not the request.</param>
    Task<MergeRequestResult> RequestAsync(string project, string task, string commit, CancellationToken cancellationToken = default);
}

/// <summary>The PR of a task on its way to the merge.</summary>
public sealed record MergeInfo
{
    /// <summary>The number of the PR, if there is one.</summary>
    public long? PullRequest { get; init; }

    /// <summary>The last commit of the PR.</summary>
    public string? Commit { get; init; }

    /// <summary>One of <see cref="MergeStatus"/>.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>The code of the stop when the task waits for the user, for example <c>ci</c> or <c>rounds</c>.</summary>
    public string? Stop { get; init; }

    /// <summary>Why a request is not possible, in the language of aiflow.</summary>
    public string? Why { get; init; }
}

/// <summary>What happened to a request.</summary>
public sealed record MergeRequestResult
{
    /// <summary>
    /// <see cref="MergeStatus.OnItsWay"/>. The queue checks everything again at its next pass; a refusal then is only a line of
    /// the queue journal.
    /// </summary>
    public string Status { get; init; } = string.Empty;
}

/// <summary>The values of <see cref="MergeInfo.Status"/>; a newer aiflow can have more.</summary>
public static class MergeStatus
{
    /// <summary>The task stopped at the review or the merge: a request is possible.</summary>
    public const string Stopped = "stopped";

    /// <summary>The PR waits for the review, is in it, or a retry is asked for already.</summary>
    public const string OnItsWay = "on_its_way";

    /// <summary>A request is refused; <see cref="MergeInfo.Why"/> says why.</summary>
    public const string NotPossible = "not_possible";
}
