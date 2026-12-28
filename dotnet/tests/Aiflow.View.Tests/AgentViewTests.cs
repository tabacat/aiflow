using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.View.Tests;

/// <summary>What the panel state and <c>aiflow status</c> say about a run of a plugin agent.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class AgentViewTests : ViewCase
{
    public AgentViewTests()
        : base("en")
    {
    }

    [Fact]
    public void ACheckSaysWhatItWaitsForAlsoInTheStatus()
    {
        Agent("agent_checking", "before");
        Says("the plugin check waits for the aiflow service");

        var monitor = new FileLock(Path.Combine(Store.Runs, "monitor.lock"));
        Assert.True(monitor.Acquire());
        try
        {
            Says("the check of the plugin acme-board runs, before the work");

            var q = Store.Queue();
            q["pauses"] = J("""{"manual": {}}""");
            Store.SaveQueue(q);
            Says("the check of the plugin acme-board: the queue is paused");

            var files = AgentRunFiles.Of(Store, "a");
            Directory.CreateDirectory(files.Folder);
            files.WriteCheck(1, "before", new AgentCheckOutcome(AgentCheckOutcome.Passed), At(0));
            Says("the check of the plugin acme-board passed, the agent waits for its start");

            q["pauses"] = new JsonObject();
            Store.SaveQueue(q);
            Agent("agent_checking", "after");
            Says("the check of the plugin acme-board runs, of the result");
        }
        finally
        {
            monitor.Release();
        }
    }

    [Fact]
    public void ABlockedSessionAsksOnlyForWhatTheQueueRecorded()
    {
        Agent("agent_working", "before");
        var sessions = J("""{"claude-1": {"state": "blocked", "waitingFor": "permission"}}""");
        Assert.Null(Row("a", sessions)["needs"]);

        Patch("a", J("""{"waits": {"sid": "claude-1", "text": "a permission"}}"""));
        Assert.Equal("the session is waiting for your answer: a permission", (string?)Row("a", sessions)["needs"]);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("agent_working")]
    [InlineData("needs_human")]
    [InlineData("done")]
    public void AnAgentHasNoPlanReviewOrMergeStep(string state)
    {
        Agent(state, "before");
        Patch("a", J($$"""{"history": [{"at": "{{At(0)}}", "from": "agent_working", "to": "{{state}}"}]}"""));
        Assert.Equal("[1,2,4,5,6]", Compact(Row("a")["skipped"]));
    }

    [Fact]
    public void OnlyAWakeNamesASecondSessionOfARun()
    {
        Assert.Equal("continued", ViewState.SessionPurpose([], 2, J("""{"why": "agent"}""")));
        var t = J($$"""{"history": [{"at": "{{At(1)}}", "to": "agent_working"}]}""");
        Assert.Null(ViewState.SessionPurpose(t, 2, J($$"""{"started_at": "{{At(0)}}"}""")));
    }

    private void Agent(string state, string phase) => Add("a", J($$"""
        {"kind": "agent", "state": "{{state}}", "agent_run": {"plugin": "acme-board", "check": {"n": 1, "phase": "{{phase}}"} },
         "sessions": {"agent": [{"id": "claude-1", "session_id": "s-1"}] } }
        """));

    private void Says(string text)
    {
        Assert.Equal(text, (string?)Row("a")["activity"]);
        Assert.Contains("plugin check · " + text, Status.Text(State(), Clock), StringComparison.Ordinal);
    }
}
