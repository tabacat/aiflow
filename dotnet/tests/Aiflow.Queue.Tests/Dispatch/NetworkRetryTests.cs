using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Queue.Dispatch;
using Aiflow.Testing;
using Aiflow.Tools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Queue.Tests.Dispatch;

/// <summary>Network disconnect handling, offline parking, auto-resume, online hosted retries, and startup-hang watchdog.</summary>
public sealed class NetworkRetryTests : ProjectCase
{
    private (FakeAgentCli Agy, Func<List<JsonObject>> Pass) WithAntigravity()
    {
        var agy = new FakeAgentCli("antigravity", Store.Root) { RunTurns = false };
        SetConfig(new JsonObject { ["planner_tool"] = new JsonObject { ["complex"] = "antigravity", ["simple"] = "antigravity" } });
        List<JsonObject> Pass() => new Dispatcher(Store, new SessionClis([Claude, agy.Cli]), Gh, Spawners,
            mergeInspect: (_, _) => new MergeCheck("wait", string.Empty, 0, true), network: NetProbe).Tick();
        return (agy, Pass);
    }

    private void Mutate(string tid, Action<JsonObject> fn)
    {
        var t = Task(tid);
        fn(t);
        Store.SaveTask(t);
    }

    private static void FailHosted(string sid, string error, double minutesAgo = 5)
    {
        var at = Time.Iso(DateTimeOffset.UtcNow.AddMinutes(-minutesAgo));
        HostedSessions.Update(sid, r =>
        {
            r["status"] = HostedSessions.Failed;
            r["error"] = error;
            r["ended_at"] = at;
            r["turn_at"] = at;
            r.Remove("holder");
            r.Remove("pid");
            r.Remove(HostedSessions.CrashedMark);
        });
    }

    [Fact]
    public void Offline_antigravity_missing_model_parks_without_pausing_queue_and_resumes_when_online()
    {
        var (_, pass) = WithAntigravity();
        Add("a");
        pass();
        var sid = Sid("a", "planner");

        NetProbe.Online = false;
        FailHosted(sid, "Antigravity CLI offers no choice of the model, but the session asks for \"gemini-4-neon\"");

        var ev1 = pass();
        Assert.DoesNotContain("needs_input", Kinds(ev1));
        Assert.Equal("planning", State("a"));
        Assert.NotNull(Task("a")[TaskKeys.NetworkStopped]);
        Assert.Null(Task("a")[TaskKeys.NetworkRetries]);
        Assert.Empty(Store.Queue()["pauses"] as JsonObject ?? []);

        // Multiple offline ticks do not burn retry budget, and other tasks (e.g. local/other CLI) still launch
        var ev2 = pass();
        Assert.DoesNotContain("needs_input", Kinds(ev2));
        Assert.Null(Task("a")[TaskKeys.NetworkRetries]);

        SetConfig(new JsonObject { ["planner_tool"] = new JsonObject { ["complex"] = "claude", ["simple"] = "claude" } });
        Add("local");
        pass();
        Assert.Equal("planning", State("local"));
        Assert.NotNull(Task("a")[TaskKeys.NetworkStopped]);

        // Flip online: auto-resumes on the next tick
        NetProbe.Online = true;
        var ev3 = pass();
        Assert.Null(Task("a")[TaskKeys.NetworkStopped]);
        Assert.Contains("resumed", Kinds(ev3));
        Assert.Equal(1, (int)(Task("a")[TaskKeys.NetworkRetries]![sid]!["n"]!));
        Assert.Equal(HostedSessions.Running, (string?)HostedSessions.Read(sid)?["status"]);
    }

    [Fact]
    public void Online_missing_model_is_not_parked_in_network_stopped()
    {
        var (_, pass) = WithAntigravity();
        Add("a");
        pass();
        var sid = Sid("a", "planner");

        NetProbe.Online = true;
        FailHosted(sid, "Antigravity CLI offers no choice of the model, but the session asks for \"gemini-4-neon\"");

        var ev = pass();
        Assert.Null(Task("a")[TaskKeys.NetworkStopped]);
        Assert.Contains("needs_input", Kinds(ev));
    }

    [Fact]
    public void Online_transient_error_on_hosted_session_retries_up_to_ApiRetryMax()
    {
        var (_, pass) = WithAntigravity();
        Add("a");
        pass();
        var sid = Sid("a", "planner");

        NetProbe.Online = true;
        for (var i = 1; i <= Dispatcher.ApiRetryMax; i++)
        {
            FailHosted(sid, "open: no answer in 180 s", minutesAgo: Dispatcher.ApiRetryWait + i);
            var ev = pass();
            Assert.DoesNotContain("needs_input", Kinds(ev));
            Assert.Equal(i, (int)(Task("a")[TaskKeys.ApiRetries]![sid]!["n"]!));
            Assert.Equal(HostedSessions.Running, (string?)HostedSessions.Read(sid)?["status"]);
        }

        // Next failure after exhausting ApiRetryMax escalates normally
        FailHosted(sid, "open: no answer in 180 s", minutesAgo: Dispatcher.ApiRetryWait + 20);
        var last = pass();
        Assert.Contains("needs_input", Kinds(last));
    }

    [Fact]
    public void Startup_hang_watchdog_stops_silent_session_when_turnAt_is_null_and_parks_offline()
    {
        var (_, pass) = WithAntigravity();
        Add("a");
        pass();
        var sid = Sid("a", "planner");

        var old = Time.Iso(DateTimeOffset.UtcNow.AddMinutes(-10));
        HostedSessions.Update(sid, r =>
        {
            r["status"] = HostedSessions.Running;
            r["started_at"] = old;
            r.Remove("turn_at");
        });
        Mutate("a", t =>
        {
            var e = Dispatcher.Cur(t, "planner")!;
            e["started_at"] = old;
            e.Remove("resumed_at");
        });

        NetProbe.Online = false;
        pass();

        Assert.Equal(HostedSessions.Stopped, (string?)HostedSessions.Read(sid)?["status"]);
        Assert.NotNull(Task("a")[TaskKeys.NetworkStopped]);
    }

    [Fact]
    public void Startup_hang_watchdog_retries_silent_turn_online_but_skips_turn_with_tool_output()
    {
        var (_, pass) = WithAntigravity();
        Add("a");
        Add("b");
        pass();
        var sidA = Sid("a", "planner");
        var sidB = Sid("b", "planner");
        var old = Time.Iso(DateTimeOffset.UtcNow.AddMinutes(-10));

        // Session A: turn_start + user only, no output
        HostedSessions.Append(sidA, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "turn_start", ["turn"] = 1, ["at"] = old }));
        HostedSessions.Append(sidA, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "user", ["turn"] = 1, ["at"] = old }));
        File.SetLastWriteTimeUtc(HostedSessions.EventLog(sidA), DateTime.UtcNow.AddMinutes(-10));

        // Session B: turn_start + user + tool event (running a long tool call)
        HostedSessions.Append(sidB, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "turn_start", ["turn"] = 1, ["at"] = old }));
        HostedSessions.Append(sidB, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "user", ["turn"] = 1, ["at"] = old }));
        HostedSessions.Append(sidB, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "tool", ["turn"] = 1, ["at"] = old }));
        File.SetLastWriteTimeUtc(HostedSessions.EventLog(sidB), DateTime.UtcNow.AddMinutes(-10));

        foreach (var (tid, sid) in new[] { ("a", sidA), ("b", sidB) })
        {
            HostedSessions.Update(sid, r =>
            {
                r["status"] = HostedSessions.Running;
                r["started_at"] = old;
                r["turn_at"] = old;
            });
            Mutate(tid, t =>
            {
                var e = Dispatcher.Cur(t, "planner")!;
                e["started_at"] = old;
                e.Remove("resumed_at");
            });
        }

        NetProbe.Online = true;
        var ev = pass();

        // A was stopped and retried
        Assert.Contains("resumed", Kinds(ev));
        Assert.Equal(1, (int)(Task("a")[TaskKeys.ApiRetries]![sidA]!["n"]!));

        // B was left untouched because it already emitted a tool event
        Assert.Null(Task("b")[TaskKeys.ApiRetries]);
        Assert.Null(Task("b")[TaskKeys.NetworkStopped]);
        Assert.Equal(HostedSessions.Running, (string?)HostedSessions.Read(sidB)?["status"]);
    }

    [Fact]
    public void AdvDiscussing_parks_offline_network_error_instead_of_needs_input()
    {
        var agy = new FakeAgentCli("antigravity", Store.Root) { RunTurns = false };
        SetConfig(new JsonObject { ["discuss_tool"] = "antigravity" });
        List<JsonObject> Pass() => new Dispatcher(Store, new SessionClis([Claude, agy.Cli]), Gh, Spawners,
            mergeInspect: (_, _) => new MergeCheck("wait", string.Empty, 0, true), network: NetProbe).Tick();

        Add("talk", new JsonObject { ["kind"] = "discuss" });
        Pass();
        Assert.Equal("discussing", State("talk"));
        var sid = Sid("talk", "planner");

        NetProbe.Online = false;
        FailHosted(sid, "Connection refused");

        var ev1 = Pass();
        Assert.DoesNotContain("needs_input", Kinds(ev1));
        Assert.NotNull(Task("talk")[TaskKeys.NetworkStopped]);

        NetProbe.Online = true;
        var ev2 = Pass();
        Assert.Null(Task("talk")[TaskKeys.NetworkStopped]);
        Assert.Contains("resumed", Kinds(ev2));
    }

    [Fact]
    public void Exhausting_NetworkRetryMax_escalates_to_needs_human()
    {
        var (_, pass) = WithAntigravity();
        Add("a");
        pass();
        var sid = Sid("a", "planner");

        NetProbe.Online = false;
        FailHosted(sid, "fetch failed");
        pass();
        Assert.NotNull(Task("a")[TaskKeys.NetworkStopped]);

        Mutate("a", t =>
        {
            t[TaskKeys.NetworkRetries] = new JsonObject
            {
                [sid] = new JsonObject { ["n"] = Dispatcher.NetworkRetryMax, ["at"] = Time.Iso() },
            };
        });

        NetProbe.Online = true;
        pass();

        Assert.Equal("needs_human", State("a"));
        Assert.Null(Task("a")[TaskKeys.NetworkStopped]);
    }

    [Fact]
    public void Launch_failure_in_agent_checking_or_ready_clears_network_stopped_without_needs_human()
    {
        Add("r", new JsonObject
        {
            ["state"] = "ready",
            ["pr"] = 10,
            [TaskKeys.NetworkStopped] = new JsonObject
            {
                ["sid"] = string.Empty,
                ["role"] = "worker",
                ["at"] = Time.Iso(),
                ["error"] = "Connection refused",
            },
        });
        Add("ag");
        Mutate("ag", t =>
        {
            t["kind"] = "agent";
            t["state"] = TaskStates.AgentChecking;
            t[TaskKeys.NetworkStopped] = new JsonObject
            {
                ["sid"] = string.Empty,
                ["role"] = "agent",
                ["at"] = Time.Iso(),
                ["error"] = "Connection refused",
            };
        });

        NetProbe.Online = false;
        Tick();
        Assert.NotNull(Task("r")[TaskKeys.NetworkStopped]);
        Assert.NotNull(Task("ag")[TaskKeys.NetworkStopped]);
        Assert.Empty(Claude.Launched);

        NetProbe.Online = true;
        Tick();

        Assert.Null(Task("r")[TaskKeys.NetworkStopped]);
        Assert.NotEqual("needs_human", State("r"));
        Assert.Equal(1, (int)(Task("r")[TaskKeys.NetworkRetries]!["worker"]!["n"]!));

        Assert.Null(Task("ag")[TaskKeys.NetworkStopped]);
        Assert.NotEqual("session", (string?)((Task("ag")["history"] as JsonArray)?[^1]?["code"]));
        Assert.Equal(1, (int)(Task("ag")[TaskKeys.NetworkRetries]!["agent"]!["n"]!));
    }

    [Fact]
    public void StoppedByApiError_falls_back_to_startedAt_when_updatedAt_and_turnAt_are_absent()
    {
        var (_, pass) = WithAntigravity();
        Add("a");
        pass();
        var sid = Sid("a", "planner");

        var old = Time.Iso(DateTimeOffset.UtcNow.AddMinutes(-(Dispatcher.ApiRetryWait + 3)));
        HostedSessions.Update(sid, r =>
        {
            r["status"] = HostedSessions.Failed;
            r["error"] = "fetch failed";
            r["started_at"] = old;
            r.Remove("ended_at");
            r.Remove("turn_at");
            r.Remove("holder");
            r.Remove("pid");
            r.Remove(HostedSessions.CrashedMark);
        });

        NetProbe.Online = true;
        var ev = pass();
        Assert.DoesNotContain("needs_input", Kinds(ev));
        Assert.Equal(1, (int)(Task("a")[TaskKeys.ApiRetries]![sid]!["n"]!));
        Assert.Equal(HostedSessions.Running, (string?)HostedSessions.Read(sid)?["status"]);
    }
}
