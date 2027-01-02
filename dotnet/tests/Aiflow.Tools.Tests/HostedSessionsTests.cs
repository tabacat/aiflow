using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

/// <summary>The session router and the sessions aiflow hosts for Codex, with a fake codex.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class HostedSessionsTests : IDisposable
{
    private readonly TempEnv _env = new();
    private readonly string _root;
    private readonly FakeClaude _claude = new();
    private readonly FakeCodex _codex;

    public HostedSessionsTests()
    {
        _root = Path.Combine(_env.Dir, "repo");
        Directory.CreateDirectory(_root);
        _codex = new FakeCodex(_root);
    }

    public void Dispose() => _env.Dispose();

    private SessionClis Clis => new([_claude, _codex.Cli]);

    // the launch a holder start got, and its thread/start params
    private static JsonObject Launch(JsonObject turn) => (JsonObject)turn["launch"]!;

    private static JsonObject Thread(JsonObject turn) => (JsonObject)Launch(turn)["codex"]!["thread"]!;

    private static JsonObject Config(JsonObject turn) => (JsonObject)Thread(turn)["config"]!;

    [Fact]
    public void The_router_picks_the_cli_by_tool_and_the_owner_by_the_id()
    {
        var savedRegistry = CliRegistry.Current;
        CliRegistry.Current = TestCliPlugins.DefaultRegistry();
        try
        {
            var clis = Clis;
            Assert.Equal("claude", clis.For(null).Tool);
            Assert.Equal("claude", clis.For("claude").Tool);
            Assert.Equal("codex", clis.For("codex").Tool);
            Assert.Throws<AiflowError>(() => clis.For("gemini")); // left the catalogue: an unknown CLI
            Assert.Throws<AiflowError>(() => clis.For("cursor"));

            Assert.Equal("codex", clis.Of("codex-1a2b3c4d").Tool);
            Assert.Same(_claude, clis.Of("claude-1a2b3c4d"));
            Assert.Same(_claude, clis.Of("a1b2c3d4")); // a background session of an older aiflow
            Assert.IsType<PluginHolderCli>(SessionClis.HostedFor("claude", _root));
            Assert.IsType<PluginHolderCli>(SessionClis.OwnerOf("claude-1a2b3c4d", _root));
            Assert.IsType<PluginHolderCli>(SessionClis.OwnerOf("codex-1a2b3c4d", _root));
            Assert.Null(SessionClis.OwnerOf("a1b2c3d4", _root));
            Assert.Equal("claude", clis.Of("cursor-1a2b3c4d").Tool); // no such CLI here
            Assert.Equal(["claude", "codex", "opencode"],
                SessionClis.HostedOf(_root, new HostedSeams { Customs = () => [] }).Select(c => c.Tool).Order(StringComparer.Ordinal));
            Assert.Equal("claude", SessionClis.EntryTool(new JsonObject { ["id"] = "s1" }));
            Assert.Equal("codex", SessionClis.EntryTool(new JsonObject { ["tool"] = "codex" }));
        }
        finally
        {
            CliRegistry.Current = savedRegistry;
        }
    }

    [Fact]
    public void One_map_holds_the_claude_sessions_and_the_hosted_ones_of_this_project()
    {
        _claude.Launch(new LaunchSpec { Agent = "aiflow:planner", Name = "planner: a", Prompt = "go" });
        var (sid, _) = Clis.For("codex").Launch(new LaunchSpec { Agent = "aiflow:worker", Name = "worker: a", Prompt = "go" });
        new FakeCodex(Path.Combine(_env.Dir, "other")).Cli.Launch(new LaunchSpec { Name = "elsewhere", Prompt = "go" });

        var map = Clis.Sessions();

        Assert.Equal(new[] { FakeClaude.Sid(1), sid! }.Order(StringComparer.Ordinal), map.Keys.Order(StringComparer.Ordinal));
        var entry = map[sid!];
        Assert.Equal(("worker: a", "codex", $"thread-{sid}", "done"),
            (JsonRead.AsString(entry["name"]), JsonRead.AsString(entry["tool"]), JsonRead.AsString(entry["sessionId"]), JsonRead.AsString(entry["state"])));
    }

    [Fact]
    public void A_session_starts_a_holder_with_the_settings_and_the_next_one_continues_the_thread()
    {
        var cli = _codex.Cli;
        var shared = Path.Combine(_env.Dir, "shared");
        var (sid, output) = cli.Launch(new LaunchSpec
        {
            Agent = "aiflow:worker",
            Name = "worker: a",
            Prompt = "do it",
            Model = "gpt-5.2",
            Effort = "high",
            Mode = "acceptEdits",
            Window = 200_000,
            Dirs = [shared],
        });

        Assert.Equal(string.Empty, output);
        Assert.StartsWith("codex-", sid, StringComparison.Ordinal);
        var first = Assert.Single(_codex.Turns);
        var argv = ((JsonArray)first["argv"]!).Select(a => JsonRead.Str(a)).ToList();
        Assert.Equal([FakeCodex.HolderExe, "--home", _env.AiflowHome, "--start", argv[4], "--sid", sid!], argv);
        Assert.Equal("do it", JsonRead.Str(first["prompt"]));
        var launch = Launch(first);
        Assert.Equal("adapter", JsonRead.AsString(launch["harness"]));
        Assert.Equal((_root, "gpt-5.2", "high"), (JsonRead.Str(launch["cwd"]), JsonRead.AsString(launch["model"]), JsonRead.AsString(launch["effort"])));
        Assert.Equal(sid, JsonRead.AsString(launch["env"]!["TAKT_SESSION"]));

        var record = HostedSessions.Read(sid!)!;
        Assert.Equal((HostedSessions.Idle, $"thread-{sid}"), (JsonRead.AsString(record["status"]), JsonRead.AsString(record["thread_id"])));
        Assert.Equal((HolderCli.Runner, HolderEvents.Format), (JsonRead.AsString(record["runner"]), JsonRead.AsString(record["format"])));
        Assert.Equal("done", HostedSessions.LastWords(sid!));

        // the holder closed after its turn: the next message starts a holder on the same thread
        var (again, _) = cli.Resume(sid!, "next", new LaunchSpec { Effort = "minimal-not-in-catalogue" });
        Assert.Equal(sid, again);
        var second = _codex.Turns[^1];
        Assert.Equal("next", JsonRead.Str(second["prompt"]));
        Assert.Equal($"thread-{sid}", JsonRead.AsString(HostedSessions.Read(sid!)!["thread_id"]));
    }

    [Fact]
    public void A_message_to_a_live_holder_goes_over_its_channel()
    {
        _codex.KeepHolder = true;
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });

        Assert.Equal(sid, _codex.Cli.Resume(sid!, "more", new LaunchSpec()).Sid);

        Assert.Single(_codex.Turns, t => t["launch"] is not null); // one holder start
        var send = Assert.Single(_codex.Channel);
        Assert.Equal(("send", "more"), (JsonRead.AsString(send["cmd"]), JsonRead.AsString(send["text"])));
        Assert.Equal(2, File.ReadAllLines(HostedSessions.EventLog(sid!)).Count(l => l.Contains("\"turn_start\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_resume_follows_the_window_of_the_project_until_the_session_has_its_own()
    {
        static (long?, string?, long?, string?) Window(string sid)
        {
            var r = HostedSessions.Read(sid)!;
            return (JsonRead.Int(r["window"]), JsonRead.AsString(r["window_source"]), JsonRead.Int(r["window_default"]), JsonRead.AsString(r["window_setting"]));
        }

        static LaunchSpec Role(long window) => new() { Name = "x", Prompt = "go", Window = window, WindowDefault = window, WindowSetting = "worker_context" };
        var (sid, _) = _codex.Cli.Launch(Role(220_000));
        Assert.Equal((220_000L, "project", 220_000L, "worker_context"), Window(sid!));

        _codex.Cli.Resume(sid!, "next", Role(300_000));
        Assert.Equal((300_000L, "project", 300_000L, "worker_context"), Window(sid!));

        HostedSessions.Update(sid!, r =>
        {
            r["window"] = 150_000;
            r["window_source"] = "session";
        });
        _codex.Cli.Resume(sid!, "next", Role(400_000));
        Assert.Equal((150_000L, "session", 400_000L, "worker_context"), Window(sid!));

        // a session of no project role: the default of aiflow, no setting to name
        var (other, _) = _codex.Cli.Launch(new LaunchSpec { Name = "y", Prompt = "go" });
        Assert.Equal((null, null, HostedCli.DefaultWindow, string.Empty), Window(other!));
    }

    [Fact]
    public void A_task_session_gets_the_task_worktree_created_by_aiflow()
    {
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "worker: t1", Prompt = "go", Worktree = "t1" });

        var path = Path.Combine(_root, ".takt", "worktrees", "t1");
        var add = Assert.Single(_codex.Commands, c => c.Contains("worktree"));
        Assert.Equal(["git", "-C", _root, "worktree", "add", "--detach", path, "refs/remotes/origin/master"], add);
        Assert.Equal(path, JsonRead.Str(HostedSessions.Read(sid!)!["cwd"]));

        _codex.Cli.Launch(new LaunchSpec { Name = "worker: t1", Prompt = "go", Worktree = "t1" });
        Assert.Single(_codex.Commands, c => c.Contains("worktree")); // it exists: no second git worktree add
    }

    [Fact]
    public void A_failed_turn_keeps_the_error_and_a_dead_host_becomes_a_failed_turn()
    {
        _codex.FailTurn = true;
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });
        var record = HostedSessions.Read(sid!)!;
        Assert.Equal((HostedSessions.Failed, "model refused"), (JsonRead.AsString(record["status"]), JsonRead.AsString(record["error"])));
        Assert.Equal("blocked", JsonRead.AsString(_codex.Cli.Sessions()[sid!]["state"]));

        _codex.FailTurn = false;
        _codex.RunTurns = false;
        var (live, _) = _codex.Cli.Launch(new LaunchSpec { Name = "y", Prompt = "go" });
        Assert.Equal("working", JsonRead.AsString(_codex.Cli.Sessions()[live!]["state"]));
        _codex.Live.Clear(); // the host died without writing the end of its turn

        var entry = _codex.Cli.Sessions()[live!];
        Assert.Equal("blocked", JsonRead.AsString(entry["state"]));
        Assert.Contains(Lang.L("без результата", "without a result"), JsonRead.Str(entry["error"]));
        Assert.Equal(HostedSessions.Failed, JsonRead.AsString(HostedSessions.Read(live!)!["status"]));
    }

    [Fact]
    public void A_message_to_a_running_session_goes_into_its_turn()
    {
        _codex.RunTurns = false;
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });
        Assert.Equal("working", JsonRead.AsString(_codex.Cli.Sessions()[sid!]["state"]));

        // the holder of the running turn takes it (it steers the message into the turn)
        Assert.Equal(sid, _codex.Cli.Resume(sid!, "more", new LaunchSpec()).Sid);
        Assert.Equal("more", JsonRead.AsString(Assert.Single(_codex.Channel)["text"]));
        Assert.Single(_codex.Turns, t => t["launch"] is not null);

        Assert.Equal(HostedSessions.Idle, JsonRead.AsString(_codex.Finish(sid!)!["status"]));
    }

    [Fact]
    public void Stop_and_rm_end_the_host_and_remove_the_files()
    {
        _codex.RunTurns = false;
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });
        var pid = JsonRead.Int(HostedSessions.Read(sid!)!["pid"])!.Value;

        Assert.True(_codex.Cli.Stop(sid!));
        Assert.Equal([pid], _codex.Killed);
        Assert.Equal("stopped", JsonRead.AsString(_codex.Cli.Sessions()[sid!]["state"]));

        Assert.True(_codex.Cli.Rm(sid!));
        Assert.Null(HostedSessions.Read(sid!));
        Assert.False(File.Exists(HostedSessions.EventLog(sid!)));
        Assert.Empty(_codex.Cli.Sessions());
    }

    private static JsonObject Record(string sid, string name) => new() { ["sid"] = sid, ["name"] = name };

    private static IEnumerable<string> Names(string? home = null) =>
        HostedSessions.All(home).Select(r => JsonRead.Str(r["name"])).Order(StringComparer.Ordinal);

    [Fact]
    public void All_sees_a_changed_a_new_and_a_removed_record_and_keeps_the_unchanged_one()
    {
        HostedSessions.Write(Record("codex-00000001", "one"));
        HostedSessions.Write(Record("codex-00000002", "two"));
        var before = HostedSessions.All().ToDictionary(r => JsonRead.Str(r["name"]));

        HostedSessions.Write(Record("codex-00000002", "two, changed"));
        HostedSessions.Write(Record("codex-00000003", "three"));
        Assert.Equal(["one", "three", "two, changed"], Names());
        Assert.Same(before["one"], HostedSessions.All().Single(r => JsonRead.Str(r["name"]) == "one")); // not parsed again

        HostedSessions.Remove("codex-00000001");
        Assert.Equal(["three", "two, changed"], Names());
    }

    [Fact]
    public void All_keeps_the_homes_apart()
    {
        var other = Path.Combine(_env.Dir, "other-home");
        HostedSessions.Write(Record("codex-00000001", "here"));
        HostedSessions.Write(Record("codex-00000001", "there"), other);

        Assert.Equal(["here"], Names());
        Assert.Equal(["there"], Names(other));
        Assert.Equal(["here"], Names());
    }

    [Fact]
    public void All_leaves_out_a_broken_record_until_it_is_repaired()
    {
        HostedSessions.Write(Record("codex-00000001", "one"));
        Assert.Equal(["one"], Names());

        File.WriteAllText(HostedSessions.RecordPath("codex-00000001"), "{\"sid\": ");
        Assert.Empty(Names());

        HostedSessions.Write(Record("codex-00000001", "repaired"));
        Assert.Equal(["repaired"], Names());
    }

    [Fact]
    public void Without_codex_the_launch_fails_with_a_message()
    {
        _codex.Installed = false;
        var (sid, output) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });
        Assert.Null(sid);
        Assert.Contains("codex", output);
        Assert.Empty(_codex.Turns);
    }

    [Fact]
    public void The_console_follows_the_events_and_there_is_no_native_codex_console()
    {
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });

        Assert.Null(_codex.Cli.Interactive(sid!));
        Assert.Equal(["aiflow", "session-events", sid!, "--chat"], _codex.Cli.AttachCommand(sid!, running: true));
    }

    [Fact]
    public void Without_a_holder_program_the_launch_fails_with_its_error()
    {
        var codex = new FakeCodex(_root);
        var cli = new PluginHolderCli(_root, TestCliPlugins.CodexDescriptor(), codex.Seams with { Holder = _ => (null, "no aiflow-holder here") }, new TestCliPlugins.FakeBridge());

        var (sid, output) = cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });

        Assert.Null(sid);
        Assert.Equal("no aiflow-holder here", output);
    }

    [Fact]
    public void Tokens_come_from_the_event_log_and_the_cost_only_with_a_price()
    {
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go", Model = "gpt-5.2" });
        _codex.Cli.Resume(sid!, "again", new LaunchSpec());

        var totals = HostedSessions.Totals(sid!)!;
        var row = (JsonObject)totals.Models["gpt-5.2"]!;
        Assert.Equal((2000L, 400L, 600L), (JsonRead.Int(row["input"]), JsonRead.Int(row["cache_read"]), JsonRead.Int(row["output"])));

        var meta = SessionMeter.Measure(sid!, "gpt-5.2", 0, Prices.Table(), Prices.Windows());
        Assert.Equal(2600, meta.Tokens);
        Assert.Null(meta.Cost);
    }

    [Fact]
    public void The_cost_comes_from_an_own_price_and_the_context_from_the_launch_window_or_an_own_window()
    {
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go", Model = "gpt-5.2" });
        _codex.Cli.Resume(sid!, "again", new LaunchSpec());

        // no window of the launch and none known for the model: no share
        Assert.Null(SessionMeter.Measure(sid!, "gpt-5.2", 0, Prices.Table(), Prices.Windows()).Context);
        // the window of the launch (`*_context`): the input of the last turn, 1200, over 4000
        Assert.Equal(30, SessionMeter.Measure(sid!, "gpt-5.2", 4000, Prices.Table(), Prices.Windows()).Context);

        AiflowJson.Write(Path.Combine(_env.AiflowHome, "config.json"), new JsonObject
        {
            ["prices"] = new JsonObject { ["gpt-5"] = new JsonObject { ["input"] = 1.0, ["output"] = 10.0, ["cache_read"] = 0.1 } },
            ["context_windows"] = new JsonObject { ["gpt-5"] = 10_000 },
        });
        var meta = SessionMeter.Measure(sid!, "gpt-5.2", 0, Prices.Table(), Prices.Windows());

        // 2000 input, 600 output, 400 cached, per million tokens
        Assert.Equal((2000 * 1.0 + 600 * 10.0 + 400 * 0.1) / 1_000_000, meta.Cost!.Value, 9);
        Assert.Equal(12, meta.Context);
    }

    [Fact]
    public void The_task_usage_counts_each_turn_once_with_its_step()
    {
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go", Model = "gpt-5.2" });
        _codex.Cli.Resume(sid!, "again", new LaunchSpec());

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var usage = Transcripts.Usage(sid!, seen, at => at is null ? null : "work")!;

        Assert.Equal((2000L, 600L, 400L, 2L, 0L), (JsonRead.Int(usage["input"]), JsonRead.Int(usage["output"]), JsonRead.Int(usage["cache_read"]),
            JsonRead.Int(usage["cycles"]), JsonRead.Int(usage["sub_cycles"])));
        Assert.Equal("gpt-5.2", JsonRead.AsString(usage["model"]));
        Assert.Equal(2L, JsonRead.Int(usage["models"]!["gpt-5.2"]!["cycles"]));
        Assert.Equal(2L, JsonRead.Int(usage["steps"]!["work"]!["cycles"]));

        var again = Transcripts.Usage(sid!, seen)!; // counted in another session of the task already
        Assert.Equal((0L, 0L), (JsonRead.Int(again["input"]), JsonRead.Int(again["cycles"])));
        Assert.Null(Transcripts.Usage("codex-00000000"));
    }

    [Fact]
    public void Transcripts_session_messages_returns_hosted_turns_and_respects_since()
    {
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go", Model = "gpt-5.2" });
        _codex.Cli.Resume(sid!, "again", new LaunchSpec());

        var messages = Transcripts.SessionMessages(sid);
        Assert.Equal(2, messages.Count);
        Assert.Equal([$"{sid}:turn1", $"{sid}:turn2"], messages.Keys.ToArray());
        Assert.All(messages.Values, m =>
        {
            Assert.Equal("gpt-5.2", m.Model);
            Assert.Equal((1000L, 300L, 200L, 0L), (m.Input, m.Output, m.CacheRead, m.CacheWrite));
        });

        var future = DateTimeOffset.UtcNow.AddHours(1);
        Assert.Empty(Transcripts.SessionMessages(sid, since: future));
    }

    [Fact]
    public void The_conversation_has_the_prompts_the_answers_and_the_tools_in_one_line()
    {
        var (sid, _) = _codex.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "do it" });
        var seq = 10;
        foreach (var line in new[]
        {
            new JsonObject { ["kind"] = "tool", ["id"] = "fc_1", ["name"] = "apply_patch", ["input"] = new JsonObject { ["path"] = "src/A.cs" }, ["status"] = "done" },
            new JsonObject { ["kind"] = "tool", ["id"] = "mcp_1", ["name"] = "aiflow.aiflow_tasks", ["input"] = new JsonObject(), ["status"] = "done" },
            new JsonObject { ["kind"] = "reasoning", ["id"] = "rs_1", ["text"] = "hidden" },
        })
        {
            line["v"] = 1;
            line["seq"] = ++seq;
            line["at"] = Time.Iso();
            line["turn"] = 1;
            HostedSessions.Append(sid!, AiflowJson.Line(line));
        }

        var (messages, total) = Transcripts.Messages(sid!);

        Assert.Equal(5, total);
        Assert.Equal(
            [("user", "do it"), ("tool", "Bash: git status"), ("assistant", "done"), ("tool", "Write: A.cs"), ("tool", "aiflow.aiflow_tasks")],
            messages.Select(m => (JsonRead.Str(m["who"]), JsonRead.Str(m["text"]))));
        Assert.All(messages, m => Assert.NotNull(JsonRead.AsString(m["at"])));
        Assert.Equal(2, Transcripts.Messages(sid!, limit: 2).Messages.Count);
    }

    [Fact]
    public void The_log_of_an_old_codex_exec_session_is_still_read()
    {
        var sid = HostedSessions.NewSid("codex");
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "codex",
            ["thread_id"] = "thread-old",
            ["name"] = "old",
            ["root"] = ClaudeEnv.NormCase(Path.GetFullPath(_root)),
            ["cwd"] = _root,
            ["model"] = "gpt-5.2",
            ["status"] = HostedSessions.Idle,
            ["started_at"] = Time.Iso(),
            ["turn"] = new JsonObject { ["prompt"] = "do it" },
        });
        foreach (var line in new JsonObject[]
        {
            new() { ["type"] = "thread.started", ["thread_id"] = "thread-old" },
            new() { ["type"] = "turn.started" },
            new() { ["type"] = "item.completed", ["item"] = new JsonObject { ["type"] = "command_execution", ["command"] = "git   status", ["exit_code"] = 0 } },
            new() { ["type"] = "item.completed", ["item"] = new JsonObject { ["id"] = "item_0", ["type"] = "agent_message", ["text"] = "old reply" } },
            new()
            {
                ["type"] = "turn.completed",
                ["usage"] = new JsonObject { ["input_tokens"] = 1200, ["cached_input_tokens"] = 200, ["output_tokens"] = 300 },
            },
        })
        {
            HostedSessions.Append(sid, AiflowJson.Line(line));
        }

        Assert.Equal("old reply", HostedSessions.LastWords(sid));
        Assert.Contains(Transcripts.Messages(sid).Messages, m => JsonRead.Str(m["text"]) == "Bash: git status");
        var row = (JsonObject)HostedSessions.Totals(sid)!.Models["gpt-5.2"]!;
        Assert.Equal((1000L, 200L, 300L), (JsonRead.Int(row["input"]), JsonRead.Int(row["cache_read"]), JsonRead.Int(row["output"])));
    }

    [Fact]
    public void Entry_includes_startedAt_when_present()
    {
        var withStart = HostedSessions.Entry(new JsonObject
        {
            ["sid"] = "antigravity-12345678",
            ["tool"] = "antigravity",
            ["status"] = HostedSessions.Running,
            ["started_at"] = "2027-01-02T07:00:00Z",
        });
        Assert.Equal("2027-01-02T07:00:00Z", (string?)withStart["startedAt"]);

        var withoutStart = HostedSessions.Entry(new JsonObject
        {
            ["sid"] = "antigravity-12345679",
            ["tool"] = "antigravity",
            ["status"] = HostedSessions.Running,
        });
        Assert.False(withoutStart.ContainsKey("startedAt"));
    }

    [Fact]
    public void TurnHasOutput_distinguishes_silent_startup_from_active_turn()
    {
        var sid = HostedSessions.NewSid("antigravity");
        Assert.False(HostedSessions.TurnHasOutput(sid));

        HostedSessions.Append(sid, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "turn_start", ["turn"] = 1 }));
        HostedSessions.Append(sid, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "user", ["turn"] = 1, ["text"] = "hi" }));
        HostedSessions.Append(sid, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "usage", ["turn"] = 1 }));
        Assert.False(HostedSessions.TurnHasOutput(sid));

        HostedSessions.Append(sid, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "reasoning", ["turn"] = 1, ["text"] = "thinking" }));
        Assert.True(HostedSessions.TurnHasOutput(sid));

        // A new turn starts silent again
        HostedSessions.Append(sid, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "turn_start", ["turn"] = 2 }));
        HostedSessions.Append(sid, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "user", ["turn"] = 2, ["text"] = "next" }));
        Assert.False(HostedSessions.TurnHasOutput(sid));

        HostedSessions.Append(sid, AiflowJson.Line(new JsonObject { ["v"] = 1, ["kind"] = "tool", ["turn"] = 2, ["name"] = "bash" }));
        Assert.True(HostedSessions.TurnHasOutput(sid));
    }

}
