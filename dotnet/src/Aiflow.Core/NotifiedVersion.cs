using System.Text.Json.Nodes;

namespace Aiflow.Core;

/// <summary>
/// The button of a notification acts only on what the notification was about: it can be pressed hours later, when the task has
/// another plan or another stop. The version is the time of the plan report or of the stop (<c>plan_at</c> and <c>stop_at</c>
/// of the task row).
/// </summary>
public static class NotifiedVersion
{
    /// <summary>Throws <see cref="AiflowError"/> when the task does not wait for the approval of this plan.</summary>
    public static void RequirePlan(Store store, JsonObject? t, string planAt)
    {
        if (t is null || JsonRead.AsString(t["state"]) != "plan_review")
        {
            throw new AiflowError(Lang.L("план уже не ждёт одобрения", "the plan no longer waits for an approval"));
        }

        // a newer plan can be reported already, and the queue pass has not read the report yet
        var newer = store.Report(JsonRead.Str(t["id"])) is JsonObject rep && JsonRead.AsString(rep["role"]) == "planner"
            && JsonRead.AsString(rep["status"]) == "plan_ready" && !JsonNode.DeepEquals(rep["rid"], t["report_seen"])
            && JsonRead.AsString(rep["at"]) != planAt;
        if (newer || JsonRead.AsString(t["plan_at"]) != planAt)
        {
            throw new AiflowError(Lang.L("план изменился: посмотрите его и одобрите снова",
                "the plan has changed: look at it and approve it again"));
        }
    }

    /// <summary>Throws <see cref="AiflowError"/> when the task is not in the stop of this time.</summary>
    public static void RequireStop(JsonObject? t, string stopAt)
    {
        if (!SameStop(t, stopAt))
        {
            throw new AiflowError(Lang.L("задача уже не ждёт повтора", "the task no longer waits for a retry"));
        }
    }

    public static bool SameStop(JsonObject? t, string stopAt) =>
        t is not null && JsonRead.AsString(t["state"]) == "needs_human" && JsonRead.AsString(t["state_at"]) == stopAt;
}
