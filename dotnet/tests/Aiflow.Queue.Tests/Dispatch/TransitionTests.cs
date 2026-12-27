using System.Text.Json.Nodes;

namespace Aiflow.Queue.Tests.Dispatch;

/// <summary>Each writer of a state numbers its entry of the history.</summary>
public sealed class TransitionTests : ProjectCase
{
    private List<(long Seq, string To)> Transitions(string tid) =>
        [.. TaskHistory.Transitions(Task(tid)).Select(t => (t.Seq, JsonRead.AsString(t.Entry["to"]) ?? string.Empty))];

    [Fact]
    public void A_pass_and_a_cancel_go_on_with_the_numbers()
    {
        Add("a");
        Tick();
        Assert.Equal([(1, string.Empty), (2, "planning")], Transitions("a"));

        TaskControl.CancelTasks(Store, ["a"], () => Clis, () => Gh, closePr: false);

        Assert.Equal((3, "cancelled"), Transitions("a")[^1]);
    }

    [Fact]
    public void The_cut_of_a_long_history_does_not_start_the_numbers_again()
    {
        Add("a", new JsonObject
        {
            ["history"] = new JsonArray([.. Enumerable.Range(1, 60).Select(n => (JsonNode)new JsonObject { ["at"] = Ago(100 - n), ["seq"] = n })]),
        });

        Tick();

        Assert.Equal(60, ((JsonArray)Task("a")["history"]!).Count);
        Assert.Equal((61, "planning"), Transitions("a")[^1]);
        Assert.Equal(2, Transitions("a")[0].Seq);
    }
}
