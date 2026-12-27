using System.Text.Json.Nodes;

namespace Aiflow.Core;

/// <summary>
/// The numbered transitions in the history of a task. The creation and each change of the state go through
/// <see cref="Add"/>; the other entries of the history (models, allowed paths, a split) have no number and are no
/// transitions.
/// </summary>
public static class TaskHistory
{
    /// <summary>The number of a transition in its history entry: 1 for the creation, then one more each time.</summary>
    public const string Seq = "seq";

    /// <summary>Adds a transition with the next number. The caller cuts the history after it, never before.</summary>
    public static JsonArray Add(JsonObject task, JsonObject entry)
    {
        if (task[TaskKeys.History] is not JsonArray history)
        {
            task[TaskKeys.History] = history = [];
        }

        entry[Seq] = Transitions(task).Select(t => t.Seq).DefaultIfEmpty().Max() + 1;
        history.Add(entry);
        return history;
    }

    /// <summary>The numbered transitions of the task that its history still has.</summary>
    public static IEnumerable<(long Seq, JsonObject Entry)> Transitions(JsonObject task) =>
        from entry in (task[TaskKeys.History] as JsonArray ?? []).OfType<JsonObject>()
        let seq = JsonRead.Int(entry[Seq])
        where seq is not null
        select (seq.Value, entry);

    /// <summary>
    /// The entries with which the task went to the user. What happens while it waits (a permission, an act of a plugin) is an
    /// entry from <c>needs_human</c> to <c>needs_human</c>, and no new stop.
    /// </summary>
    public static IEnumerable<JsonObject> Stops(JsonObject task) => (task[TaskKeys.History] as JsonArray ?? []).OfType<JsonObject>()
        .Where(h => JsonRead.AsString(h["to"]) == "needs_human" && JsonRead.AsString(h["from"]) != "needs_human");

    /// <summary>The last of <see cref="Stops"/>; null: the task never went to the user.</summary>
    public static JsonObject? LastStop(JsonObject task) => Stops(task).LastOrDefault();

    /// <summary>The code of the last stop (<see cref="HumanCodes.Codes"/>).</summary>
    public static string StopCode(JsonObject task) => JsonRead.AsString(LastStop(task)?["code"]) ?? "other";
}
