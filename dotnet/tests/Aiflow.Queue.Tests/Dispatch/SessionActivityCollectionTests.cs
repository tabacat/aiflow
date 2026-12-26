using System.Text.Json.Nodes;
using Aiflow.Tools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Queue.Tests.Dispatch;

/// <summary>
/// The pass stores the compactions and the turns of the sessions in the task (<c>session_activity</c>) and in
/// <c>coordinator.json</c>, so that they stay after the logs are deleted.
/// </summary>
public sealed class SessionActivityCollectionTests : ProjectCase
{
    private const double Day = 24 * 60;
    private const string Planner = "11111111-2222-4333-8444-555555555555";
    private const string Worker = "22222222-2222-4333-8444-555555555555";
    private const string Reviewer = "opencode-0000000a";

    private void Boundary(string conversation, params string[] times) =>
        Env.Transcript(conversation + ".jsonl", string.Concat(times.Select(at =>
            $$"""{"type":"system","subtype":"compact_boundary","uuid":"u-{{at}}","timestamp":"{{at}}"}""" + "\n")), "p");

    private static void Turn(string sid, string from, string to, bool compacted = false)
    {
        HostedSessions.Append(sid, $$"""{"kind": "turn_start", "at": "{{from}}", "turn": 1}""");
        if (compacted)
        {
            HostedSessions.Append(sid, $$"""{"kind": "system", "code": "compacted", "at": "{{to}}", "turn": 1}""");
        }

        HostedSessions.Append(sid, $$"""{"kind": "turn_end", "at": "{{to}}", "turn": 1}""");
    }

    private static JsonObject Session(string id, string conversation, double startedAgo) =>
        new() { ["id"] = id, ["session_id"] = conversation, ["started_at"] = Ago(startedAgo) };

    private static JsonObject Sessions(params (string Role, JsonObject Entry)[] entries)
    {
        var all = new JsonObject();
        foreach (var (role, entry) in entries)
        {
            if (all[role] is not JsonArray list)
            {
                all[role] = list = [];
            }

            list.Add(entry);
        }

        return all;
    }

    private void Runs(string tid, params string[] sids) => AiflowJson.Write(Path.Combine(Store.Runs, tid, "reviewer.json"),
        new JsonObject { ["runs"] = new JsonArray([.. sids.Select(sid => (JsonNode?)new JsonObject { ["hosted_sid"] = sid, ["model"] = "m" })]) });

    private JsonObject? Activity(string tid, string conversation) => Task(tid)["session_activity"]?[conversation] as JsonObject;

    private static int Compactions(JsonObject? activity) => SessionActivity.Compactions(activity).Count();

    private static double Minutes(JsonObject? activity) => SessionActivity.Turns(activity).Sum(t => t.Minutes);

    [Fact]
    public void A_pass_stores_the_work_of_the_sessions_and_the_reviewer()
    {
        var (first, second) = (Ago(100), Ago(50));
        Add("a", new JsonObject
        {
            ["state"] = "in_progress",
            ["sessions"] = Sessions(
                ("worker", Session("claude-0000000b", Worker, 80)), ("planner", Session("claude-0000000a", Planner, 120))),
        });
        Boundary(Planner, first);
        Boundary(Worker, first, second); // the worker's transcript begins with a copy of the planner's
        Turn("claude-0000000a", Ago(110), Ago(100), compacted: true); // the transcript has it already
        Turn("claude-0000000b", Ago(70), Ago(50));
        Runs("a", Reviewer, Reviewer);
        Turn(Reviewer, Ago(40), Ago(35), compacted: true);

        Tick();

        var (planner, worker, reviewer) = (Activity("a", Planner), Activity("a", Worker), Activity("a", Reviewer));
        Assert.Equal(["planner", "worker", "reviewer"], new[] { planner, worker, reviewer }.Select(x => (string?)x!["role"]));
        Assert.Equal([first], SessionActivity.Compactions(planner));
        Assert.Equal([second], SessionActivity.Compactions(worker));
        Assert.Equal(1, Compactions(reviewer));
        Assert.Equal([10.0, 20.0, 5.0], new[] { planner, worker, reviewer }.Select(x => Math.Round(Minutes(x))));
    }

    [Fact]
    public void A_session_in_two_roles_counts_for_the_first_one()
    {
        Add("a", new JsonObject
        {
            ["state"] = "in_progress",
            ["sessions"] = Sessions(("worker", Session("claude-0000000a", Planner, 60)), ("planner", Session("claude-0000000a", Planner, 120))),
        });
        Turn("claude-0000000a", Ago(110), Ago(100));

        Tick();

        var entry = Assert.Single((JsonObject)Task("a")["session_activity"]!);
        Assert.Equal("planner", (string?)entry.Value!["role"]);
        Assert.Equal(10, Minutes((JsonObject)entry.Value), 1);
    }

    [Fact]
    public void The_work_stays_when_the_logs_are_gone()
    {
        Add("a", new JsonObject { ["state"] = "in_progress", ["sessions"] = Sessions(("worker", Session("claude-0000000a", Worker, 120))) });
        Boundary(Worker, Ago(100));
        Turn("claude-0000000a", Ago(110), Ago(100));
        Tick();
        var before = Activity("a", Worker)!.DeepClone();

        File.Delete(HostedSessions.EventLog("claude-0000000a"));
        File.Delete(Path.Combine(Env.ClaudeDir, "projects", "p", Worker + ".jsonl"));
        Transcripts.ForgetCaches();
        Tick();

        Assert.True(JsonNode.DeepEquals(before, Activity("a", Worker)));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("merged")]
    public void The_last_work_is_collected_before_the_task_is_cleaned(string state)
    {
        Add("a", new JsonObject { ["state"] = state, ["sessions"] = Sessions(("worker", Session("claude-0000000a", Worker, 120))) });
        Turn("claude-0000000a", Ago(110), Ago(100));
        Add("empty", new JsonObject { ["state"] = state });

        Tick();

        Assert.True(JsonRead.Truthy(Task("a")["cleaned"]));
        Assert.Equal(10, Minutes(Activity("a", Worker)), 1);
        Assert.True(JsonRead.Truthy(Task("empty")["cleaned"]));
        Assert.Empty((JsonObject)Task("empty")["session_activity"]!); // nothing to look for later
    }

    [Fact]
    public void Older_tasks_are_read_once_a_few_in_a_pass()
    {
        void Old(string tid, double days) => Add(tid, new JsonObject
        {
            ["state"] = "merged",
            ["cleaned"] = true,
            ["state_at"] = Ago(days * Day),
            ["sessions"] = Sessions(("worker", Session("claude-0000000a", Worker, days * Day))),
        });
        foreach (var i in Enumerable.Range(0, 12))
        {
            Old($"t{i}", 30);
        }

        Old("ancient", 91);
        Boundary(Worker, Ago(30 * Day));
        int Read() => Store.Tasks().Count(t => t.ContainsKey("session_activity"));

        Tick();
        Assert.Equal(10, Read());
        Tick();
        Assert.Equal(12, Read());
        Assert.False(Task("ancient").ContainsKey("session_activity"));
        Assert.Equal(1, Compactions(Activity("t0", Worker)));

        Boundary(Worker, Ago(30 * Day), Ago(29 * Day));
        Transcripts.ForgetCaches();
        Tick();
        Assert.Equal(1, Compactions(Activity("t0", Worker))); // not read a second time
    }

    [Fact]
    public void An_old_silent_coordinator_chat_is_collected_once()
    {
        const string sid = "claude-0000000c";
        AiflowJson.Write(Path.Combine(Store.Runs, "coordinator.json"), new JsonObject
        {
            ["sessions"] = new JsonObject
            {
                [Planner] = new JsonObject { ["sid"] = sid, ["started_at"] = Ago(3 * Day), ["at"] = Ago(2 * Day), ["usage"] = new JsonObject { ["output"] = 5 } },
            },
        });
        Boundary(Planner, Ago(2 * Day));
        File.SetLastWriteTimeUtc(Path.Combine(Env.ClaudeDir, "projects", "p", Planner + ".jsonl"), DateTime.UtcNow.AddDays(-2));
        Turn(sid, Ago(2 * Day), Ago((2 * Day) - 10));
        JsonObject Chat() => (JsonObject)Usage.CoordinatorSessions(Store)[Planner]!;
        var at = (string?)Chat()["at"];

        Usage.CollectCoordinatorUsage(Store);
        var activity = (JsonObject)Chat()["session_activity"]!;
        Assert.Equal(1, Compactions(activity));
        Assert.Equal(10, Minutes(activity), 1);
        Assert.False(activity.ContainsKey("role"));
        Assert.Equal((at, 5), ((string?)Chat()["at"], (int)Chat()["usage"]!["output"]!)); // its usage is as it was

        Turn(sid, Ago(60), Ago(50));
        Usage.CollectCoordinatorUsage(Store);
        Assert.Equal(10, Minutes((JsonObject)Chat()["session_activity"]!), 1); // silent, so not read again
    }
}
