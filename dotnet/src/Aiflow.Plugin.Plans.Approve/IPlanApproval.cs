namespace Aiflow.Plugin.Plans.Approve;

/// <summary>Approves plans in place of the user (the critical right <c>plans.approve</c>).</summary>
public interface IPlanApproval
{
    /// <summary>
    /// The plans that wait for the user, of one project or of all. Not here: a task without a plan, a plan that aiflow approves
    /// itself, and one that is approved already.
    /// </summary>
    Task<IReadOnlyList<WaitingPlan>> ListAsync(string? project = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves this version of the plan. It throws <c>PluginException</c> when the plan has changed, has open questions or does
    /// not have an amendment of the user yet. A second call for the same plan changes nothing.
    /// </summary>
    /// <param name="project">The id of the project.</param>
    /// <param name="task">The id of the task.</param>
    /// <param name="planVersion">The <see cref="WaitingPlan.PlanVersion"/> that you have seen.</param>
    /// <param name="cancellationToken">Ends the wait for the answer, not the approval.</param>
    Task<PlanApprovalResult> ApproveAsync(string project, string task, string planVersion, CancellationToken cancellationToken = default);
}

/// <summary>A plan that waits for an approval.</summary>
public sealed record WaitingPlan
{
    /// <summary>The id of the project.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>The id of the task.</summary>
    public string Task { get; init; } = string.Empty;

    /// <summary>The title of the task.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>The number of the PR whose description is the plan.</summary>
    public long PullRequest { get; init; }

    /// <summary>The version of the plan. Compare it only for equality.</summary>
    public string PlanVersion { get; init; } = string.Empty;
}

/// <summary>What happened to an approval.</summary>
public sealed record PlanApprovalResult
{
    /// <summary>
    /// The queue is busy and approves the plan after its pass, with all checks again. A refusal then is only a line of the
    /// queue journal: read the list again.
    /// </summary>
    public bool Queued { get; init; }
}
