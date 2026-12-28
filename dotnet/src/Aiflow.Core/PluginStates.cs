namespace Aiflow.Core;

/// <summary>
/// The states of a task that an app plugin sees. They are a promise to plugins of other people: the internal states can
/// change, these stay.
/// </summary>
public static class PluginStates
{
    public const string PlanReview = "plan_review";

    public const string NeedsUser = "needs_user";

    /// <summary>The internal state → the public one.</summary>
    public static readonly IReadOnlyDictionary<string, string> Public = new Dictionary<string, string>
    {
        ["new"] = "queued",
        ["planning"] = "planning",
        ["designing"] = "planning",
        ["plan_check"] = "planning",
        ["discussing"] = "planning",
        ["goal_working"] = "planning",
        ["plan_review"] = PlanReview,
        ["approved"] = "approved",
        ["in_progress"] = "working",
        ["goal_waiting"] = "working",
        [TaskStates.AgentWorking] = "working",
        [TaskStates.AgentChecking] = "working",
        ["ready"] = "review",
        ["in_review"] = "review",
        ["needs_human"] = NeedsUser,
        ["answered"] = "answered",
        ["merged"] = "merged",
        ["done"] = "done",
        ["cancelled"] = "cancelled",
    };

    /// <summary>The public state; a state of a newer aiflow goes as it is: a plugin ignores what it does not know.</summary>
    public static string Of(string? state) => Public.GetValueOrDefault(state ?? "new", state ?? string.Empty);
}
