using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The checks of a run that the service makes after a pass, with a plugin whose answers the test gives.</summary>
public sealed class AgentChecksTests : ServiceCase
{
    private const string Id = "paint";
    private static readonly AgentCheckOutcome Passed = new(AgentCheckOutcome.Passed);

    private readonly FakeChecks _plugin = new();
    private readonly ConcurrentQueue<string> _hurried = new();

    private AgentRunFiles Files => AgentRunFiles.Of(Store, Id);

    private AgentChecks Checks() => new(_plugin, _hurried.Enqueue, _ => { }, Clock);

    private void Ask(long n = 1, string phase = AgentCheckOutcome.After, Action<JsonObject>? change = null)
    {
        if (Files.Run() is null)
        {
            Files.Create(new AgentRun
            {
                Plugin = "acme",
                Agent = "analyst",
                Access = AgentAccess.Read,
                Format = AgentRun.PlainText,
                Before = ["fresh"],
                After = ["complete", "polite"],
            }, "Work.", null);
        }

        Files.Change(s => s["accepted"] = new JsonObject { ["file"] = "result.txt" });
        var task = new JsonObject
        {
            ["id"] = Id,
            ["state"] = TaskStates.AgentChecking,
            [TaskKeys.AgentRun] = new JsonObject { ["check"] = new JsonObject { ["n"] = n, ["phase"] = phase, ["at"] = "2026-03-01T10:00:00+00:00", ["id"] = "one" } },
        };
        change?.Invoke(task);
        Store.SaveTask(task);
    }

    private static void Until(Func<bool> done) => Assert.True(SpinWait.SpinUntil(done, TimeSpan.FromSeconds(20)));

    private AgentCheckOutcome Outcome(long n = 1)
    {
        Until(() => Files.Check(n) is not null);
        return Files.Check(n)!;
    }

    [Fact]
    public void The_names_run_in_order_once_and_the_project_is_hurried()
    {
        Ask();
        using var checks = Checks();
        checks.Look(Store);

        Assert.Equal(Passed, Outcome());
        Until(() => !_hurried.IsEmpty);
        checks.Look(Store);
        Assert.Equal([("complete", Root), ("polite", Root)], _plugin.Calls.Select(c => (c.Name, c.WorkFolder)));
        Assert.All(_plugin.Calls, c => Assert.Equal(Path.Combine(Store.Runs, Id, "result.txt"), c.Result));
        Assert.Equal([Root], _hurried);
    }

    [Fact]
    public void A_check_before_the_work_has_no_result_and_its_refusal_is_no_failure()
    {
        _plugin.Answer = (_, _) => Task.FromResult(new AgentCheckOutcome(AgentCheckOutcome.Refused, "nothing new"));
        Ask(phase: AgentCheckOutcome.Before);
        using var checks = Checks();
        checks.Look(Store);

        Assert.Equal("nothing new", Outcome().Reason);
        Assert.Null(Assert.Single(_plugin.Calls).Result);
        Assert.Empty((JsonArray)Files.State()["failed"]!);
    }

    [Fact]
    public void A_refused_result_is_a_failure_and_no_longer_accepted()
    {
        _plugin.Answer = (_, _) => Task.FromResult(new AgentCheckOutcome(AgentCheckOutcome.Refused, "too short"));
        Ask();
        Directory.CreateDirectory(Path.Combine(Root, ".claude", "worktrees", Id));
        using var checks = Checks();
        checks.Look(Store);

        Assert.Equal(new AgentCheckOutcome(AgentCheckOutcome.Refused, "too short"), Outcome());
        var call = Assert.Single(_plugin.Calls); // the second name is not asked
        Assert.Equal(Path.Combine(Root, ".claude", "worktrees", Id), call.WorkFolder);
        var failure = Assert.Single((JsonArray)Files.State()["failed"]!)!;
        Assert.Equal(("check", "too short", 1L), (JsonRead.Str(failure["kind"]), JsonRead.Str(failure["reason"]), JsonRead.Int(failure["n"])));
        Assert.Null(Files.State()["accepted"]);
    }

    [Fact]
    public void An_error_of_the_plugin_is_a_broken_check_and_not_a_failure_of_the_agent()
    {
        _plugin.Answer = (_, _) => throw new InvalidOperationException("boom");
        Ask();
        using var checks = Checks();
        checks.Look(Store);

        Assert.Equal(AgentCheckOutcome.Broken, Outcome().Outcome);
        Assert.Contains("boom", Outcome().Reason, StringComparison.Ordinal);
        Assert.Empty((JsonArray)Files.State()["failed"]!);
        Assert.NotNull(Files.State()["accepted"]);
    }

    [Fact]
    public void Without_its_plugin_a_check_of_the_service_is_broken()
    {
        Ask();
        var host = new ServiceHost(Seams);
        host.TickProject(Root, forced: true, many: false);

        Assert.Equal(AgentCheckOutcome.Broken, Outcome().Outcome);
        Assert.Contains("acme", Outcome().Reason, StringComparison.Ordinal);
        Until(() => host.TakeUrgent().Count > 0);
        host.ReleaseProjects();
        host.Plugins.Dispose();
    }

    [Fact]
    public void A_running_check_is_not_started_again_and_holds_no_lock()
    {
        var gate = Gate();
        Ask();
        using var checks = Checks();
        checks.Look(Store);
        Until(() => !_plugin.Calls.IsEmpty);
        checks.Look(Store);

        var tick = new FileLock(Path.Combine(Store.Runs, "tick.lock"));
        Assert.True(tick.Acquire());
        tick.Release();
        gate.SetResult(Passed);
        Assert.Equal(Passed, Outcome());
        Assert.Equal(2, _plugin.Calls.Count);
    }

    [Fact]
    public void A_restart_runs_a_check_without_an_outcome_again()
    {
        Gate();
        Ask();
        var first = Checks();
        first.Look(Store);
        Until(() => !_plugin.Calls.IsEmpty);
        first.Dispose();
        Assert.Null(Files.Check(1));

        _plugin.Answer = (_, _) => Task.FromResult(Passed);
        using var second = Checks();
        second.Look(Store);
        Assert.Equal(Passed, Outcome());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_check_that_nobody_waits_for_is_cancelled_and_writes_nothing(bool cancelled)
    {
        Gate();
        Ask();
        using var checks = Checks();
        checks.Look(Store);
        Until(() => !_plugin.Calls.IsEmpty);
        var stop = _plugin.Stops.First();

        _plugin.Answer = (_, _) => Task.FromResult(Passed);
        Ask(2, change: t => t["state"] = cancelled ? "cancelled" : TaskStates.AgentChecking);
        checks.Look(Store);

        Assert.True(stop.IsCancellationRequested);
        if (!cancelled)
        {
            Assert.Equal(Passed, Outcome(2));
        }

        Assert.Null(Files.Check(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_old_check_does_not_answer_for_a_new_run_with_the_same_id_and_number(bool seen)
    {
        var old = new TaskCompletionSource<AgentCheckOutcome>();
        _plugin.Answer = (_, _) => old.Task; // does not listen to the cancel
        Ask();
        using var checks = Checks();
        checks.Look(Store);
        Until(() => !_plugin.Calls.IsEmpty);

        var next = Gate();
        Ask(change: t => t[TaskKeys.AgentRun]!["check"]!["id"] = "two"); // in the same second
        if (seen)
        {
            checks.Look(Store);
            Until(() => _plugin.Calls.Count == 2); // it does not wait for the end of the old one
        }

        old.SetResult(new AgentCheckOutcome(AgentCheckOutcome.Refused, "old"));
        if (!seen)
        {
            checks.Look(Store);
            Until(() => _plugin.Calls.Count == 2);
        }

        Assert.Null(Files.Check(1));
        Assert.Empty((JsonArray)Files.State()["failed"]!);
        next.SetResult(Passed);
        Assert.Equal(Passed, Outcome());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Checks_that_end_inside_the_cancel_do_not_break_it(bool dispose)
    {
        // the continuation of the check runs in the callback of the cancel
        _plugin.Answer = (_, stop) =>
        {
            var end = new TaskCompletionSource<AgentCheckOutcome>();
            stop.Register(() => end.TrySetCanceled(stop));
            return end.Task;
        };
        Ask();
        var other = Store.Task(Id)!;
        other["id"] = "other";
        Store.SaveTask(other);
        AgentRunFiles.Of(Store, "other").Create(Files.Run()!, "Work.", null);
        using var checks = Checks();
        checks.Look(Store);
        Until(() => _plugin.Calls.Count == 2);

        if (dispose)
        {
            checks.Dispose();
        }
        else
        {
            foreach (var id in new[] { Id, "other" })
            {
                var t = Store.Task(id)!;
                t["state"] = "cancelled";
                Store.SaveTask(t);
            }

            checks.Look(Store);
        }

        Assert.All(_plugin.Stops, s => Assert.True(s.IsCancellationRequested));
        Assert.Null(Files.Check(1));
    }

    [Fact]
    public void A_stop_between_the_failure_and_the_outcome_adds_no_second_failure()
    {
        Ask();
        Files.Change(s =>
        {
            ((JsonArray)s["failed"]!).Add(new JsonObject { ["kind"] = "check", ["reason"] = "too short", ["n"] = 1 });
            s["accepted"] = null;
            return true;
        });
        using var checks = Checks();
        checks.Look(Store);

        Assert.Equal(new AgentCheckOutcome(AgentCheckOutcome.Refused, "too short"), Outcome());
        Assert.Single((JsonArray)Files.State()["failed"]!);
        Assert.Empty(_plugin.Calls);
    }

    [Fact]
    public void A_paused_task_or_queue_starts_no_check()
    {
        using var checks = Checks();
        Ask(change: t => t["hold"] = new JsonObject { ["at"] = "t" });
        checks.Look(Store);
        Ask();
        Store.SaveQueue(new JsonObject { ["pauses"] = new JsonObject { ["manual"] = new JsonObject() } });
        checks.Look(Store);
        Assert.Empty(_plugin.Calls);

        Store.SaveQueue(new JsonObject { ["pauses"] = new JsonObject() });
        checks.Look(Store);
        Assert.Equal(Passed, Outcome());
    }

    [Fact]
    public void The_service_looks_after_each_pass()
    {
        Ask();
        var host = new ServiceHost(Seams with { AgentChecks = _plugin });
        host.TickProject(Root, forced: true, many: false);

        Assert.Equal(Passed, Outcome());
        Until(() => host.TakeUrgent().Count > 0);
        host.ReleaseProjects();
    }

    // the plugin answers when the test says so
    private TaskCompletionSource<AgentCheckOutcome> Gate()
    {
        var gate = new TaskCompletionSource<AgentCheckOutcome>();
        _plugin.Answer = (_, stop) => gate.Task.WaitAsync(stop);
        return gate;
    }

    private sealed class FakeChecks : IAgentChecks
    {
        public ConcurrentQueue<AgentCheckCall> Calls { get; } = new();

        public ConcurrentQueue<CancellationToken> Stops { get; } = new();

        public Func<AgentCheckCall, CancellationToken, Task<AgentCheckOutcome>> Answer { get; set; } = (_, _) => Task.FromResult(Passed);

        public Task<AgentCheckOutcome> CheckAsync(AgentCheckCall call, CancellationToken cancellation)
        {
            Stops.Enqueue(cancellation);
            Calls.Enqueue(call);
            return Answer(call, cancellation);
        }
    }
}

/// <summary>What the panel refuses for a run of a plugin agent.</summary>
public sealed class AgentTaskActionTests : PanelCase
{
    [Theory]
    [InlineData("amend", "\"more\"")]
    [InlineData("auto_approve", "true")]
    [InlineData("allow_paths", "[\"x/**\"]")]
    [InlineData("after", "\"b\"")]
    [InlineData("approve", "\"\"")]
    [InlineData("add_files", """{"files":[{"name":"a.txt","data":"eA=="}]}""")]
    public void The_plugin_sets_the_work_of_its_agent(string action, string value)
    {
        Store.SaveTask(new JsonObject { ["id"] = "b", ["state"] = "new", ["kind"] = "task" });
        Store.SaveTask(new JsonObject { ["id"] = "a", ["state"] = TaskStates.AgentWorking, ["kind"] = TaskStates.AgentKind });
        var before = Store.Task("a")!.ToJsonString();

        var (status, body) = Run(action, new JsonObject { ["id"] = "a", ["value"] = JsonNode.Parse(value) });

        Assert.Equal(400, status);
        Assert.Contains("агента плагина", body.ToJsonString(AiflowJsonText), StringComparison.Ordinal);
        Assert.Equal(before, Store.Task("a")!.ToJsonString());
        Assert.Empty(Taken(Store));
    }

    private static readonly System.Text.Json.JsonSerializerOptions AiflowJsonText = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
