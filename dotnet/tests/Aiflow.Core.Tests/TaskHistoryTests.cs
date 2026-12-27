using System.Text.Json.Nodes;

namespace Aiflow.Core.Tests;

/// <summary>The numbered transitions of a task and the states that the plugins see.</summary>
public sealed class TaskHistoryTests
{
    [Fact]
    public void EveryStateHasAPublicOne() =>
        Assert.Equal(TaskStates.StageLabel.Keys.Order(StringComparer.Ordinal), PluginStates.Public.Keys.Order(StringComparer.Ordinal));

    [Fact]
    public void AStateOfANewerAiflowGoesAsItIs() => Assert.Equal(("queued", "flying"), (PluginStates.Of(null), PluginStates.Of("flying")));

    [Fact]
    public void TheCreationIsTheFirstTransition() =>
        Assert.Equal(1, Assert.Single(TaskHistory.Transitions(TaskIntake.NormalizeTask(new JsonObject { ["id"] = "a", ["text"] = "x" }))).Seq);

    [Fact]
    public void TheNumberGoesOnOverEntriesWithoutOneAndAfterACut()
    {
        var task = new JsonObject { ["history"] = new JsonArray(new JsonObject { ["from"] = "new", ["to"] = "planning" }) }; // of an old version
        TaskHistory.Add(task, new JsonObject { ["to"] = "a" });
        ((JsonArray)task["history"]!).Add(new JsonObject { ["event"] = "models" });
        TaskHistory.Add(task, new JsonObject { ["to"] = "b" });
        Assert.Equal([1L, 2L], TaskHistory.Transitions(task).Select(t => t.Seq));

        ((JsonArray)task["history"]!).RemoveAt(0);
        ((JsonArray)task["history"]!).RemoveAt(0);
        TaskHistory.Add(task, new JsonObject { ["to"] = "c" });
        Assert.Equal([2L, 3L], TaskHistory.Transitions(task).Select(t => t.Seq));
    }
}
