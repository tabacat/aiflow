using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using Aiflow.Tools.Holder;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

/// <summary>The copy of the holder program and the reader of the unified event log.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class HolderTests : IDisposable
{
    private readonly TempEnv _env = new();

    public void Dispose() => _env.Dispose();

    private string Program(string text)
    {
        var path = Path.Combine(_env.Dir, "app", HolderInstall.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void A_release_copies_the_holder_once_under_its_version()
    {
        var home = Path.Combine(_env.Dir, "home");
        var source = Program("v1");

        var (path, error) = HolderInstall.Ensure(home, source, "1.4.0");

        Assert.Null(error);
        Assert.Equal(Path.Combine(home, "holder", "1.4.0", HolderInstall.ExeName), path);
        Assert.Equal("v1", File.ReadAllText(path!));
        Assert.Equal((path, null), HolderInstall.Ensure(home, source, "1.4.0"));
    }

    [Fact]
    public void A_development_build_keys_the_copy_by_the_content()
    {
        var home = Path.Combine(_env.Dir, "home");
        var source = Program("build one");
        var first = HolderInstall.Ensure(home, source, BuildInfo.DevVersion).Path!;
        File.WriteAllText(source, "build two, longer");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(1));

        var second = HolderInstall.Ensure(home, source, BuildInfo.DevVersion).Path!;

        Assert.NotEqual(first, second);
        Assert.StartsWith(BuildInfo.DevVersion + "-", Path.GetFileName(Path.GetDirectoryName(second)));
        Assert.Equal("build one", File.ReadAllText(first)); // a running holder keeps its copy
        Assert.Equal("build two, longer", File.ReadAllText(second));
    }

    [Fact]
    public void A_missing_holder_is_an_error_that_names_the_way_out()
    {
        var (path, error) = HolderInstall.Ensure(_env.Dir, Path.Combine(_env.Dir, "none"), "1.0.0");

        Assert.Null(path);
        Assert.Contains(HolderInstall.Variable, error);
    }

    private string StandaloneApp(string text, string fileName = "takt.exe")
    {
        var path = Path.Combine(_env.Dir, "install", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void EnsureApp_copies_standalone_single_file_exe_once_and_hashes_dev_builds()
    {
        var home = Path.Combine(_env.Dir, "home");
        var app = StandaloneApp("single-file-v1");

        var staged = HolderInstall.EnsureApp(home, [app], "1.5.0");
        var expected = Path.Combine(home, "holder", "1.5.0", "takt.exe");
        Assert.Equal([expected], staged);
        Assert.Equal("single-file-v1", File.ReadAllText(expected));
        Assert.Equal([expected], HolderInstall.EnsureApp(home, [app], "1.5.0"));
        Assert.Equal([expected], HolderInstall.EnsureApp(home, [expected], "1.5.0"));

        var dev1 = Assert.Single(HolderInstall.EnsureApp(home, [app], BuildInfo.DevVersion)!);
        File.WriteAllText(app, "single-file-v2-longer");
        File.SetLastWriteTimeUtc(app, DateTime.UtcNow.AddMinutes(1));
        var dev2 = Assert.Single(HolderInstall.EnsureApp(home, [app], BuildInfo.DevVersion)!);

        Assert.NotEqual(dev1, dev2);
        Assert.StartsWith(BuildInfo.DevVersion + "-", Path.GetFileName(Path.GetDirectoryName(dev2)));
        Assert.Equal("single-file-v1", File.ReadAllText(dev1));
        Assert.Equal("single-file-v2-longer", File.ReadAllText(dev2));
    }

    [Fact]
    public void EnsureApp_leaves_multi_arg_framework_dependent_and_missing_paths_unchanged()
    {
        var home = Path.Combine(_env.Dir, "home");

        IReadOnlyList<string> multiArg = ["dotnet", Path.Combine(_env.Dir, "takt.dll")];
        Assert.Same(multiArg, HolderInstall.EnsureApp(home, multiArg, "1.5.0"));

        IReadOnlyList<string> missing = [Path.Combine(_env.Dir, "missing", "takt.exe")];
        Assert.Same(missing, HolderInstall.EnsureApp(home, missing, "1.5.0"));

        var dllDir = Path.Combine(_env.Dir, "with-dll");
        Directory.CreateDirectory(dllDir);
        var withDll = Path.Combine(dllDir, "takt.exe");
        File.WriteAllText(withDll, "apphost");
        File.WriteAllText(Path.Combine(dllDir, "takt.dll"), "assembly");
        IReadOnlyList<string> dllArgv = [withDll];
        Assert.Same(dllArgv, HolderInstall.EnsureApp(home, dllArgv, "1.5.0"));

        var depsDir = Path.Combine(_env.Dir, "with-deps");
        Directory.CreateDirectory(depsDir);
        var withDeps = Path.Combine(depsDir, "takt.exe");
        File.WriteAllText(withDeps, "apphost");
        File.WriteAllText(Path.Combine(depsDir, "takt.deps.json"), "{}");
        IReadOnlyList<string> depsArgv = [withDeps];
        Assert.Same(depsArgv, HolderInstall.EnsureApp(home, depsArgv, "1.5.0"));

        Assert.False(Directory.Exists(Path.Combine(home, "holder")));
    }

    [Fact]
    public void StageAdapterArgv_rewrites_cli_adapter_and_leaves_other_adapters_untouched()
    {
        var installExe = StandaloneApp("v1");
        var stagedExe = Path.Combine(_env.Dir, "home", "holder", "1.5.0", "takt.exe");

        var adapterLaunch = new JsonObject
        {
            ["adapter_argv"] = new JsonArray(installExe, HolderInstall.CliAdapterCommand, "--plugin", "cli-antigravity"),
        };
        HolderInstall.StageAdapterArgv(adapterLaunch, [installExe], [stagedExe]);
        Assert.Equal(stagedExe, JsonRead.Str(adapterLaunch["adapter_argv"]![0]));
        Assert.Equal(HolderInstall.CliAdapterCommand, JsonRead.Str(adapterLaunch["adapter_argv"]![1]));

        var claudeLaunch = new JsonObject
        {
            ["adapter_argv"] = new JsonArray(installExe, "claude-adapter.mjs"),
        };
        HolderInstall.StageAdapterArgv(claudeLaunch, [installExe], [stagedExe]);
        Assert.Equal(installExe, JsonRead.Str(claudeLaunch["adapter_argv"]![0]));

        var staleExe = Path.Combine(_env.Dir, "gone", "takt.exe");
        var staleLaunch = new JsonObject
        {
            ["adapter_argv"] = new JsonArray(staleExe, HolderInstall.CliAdapterCommand, "--plugin", "cli-codex"),
        };
        HolderInstall.StageAdapterArgv(staleLaunch, [installExe], [stagedExe]);
        Assert.Equal(stagedExe, JsonRead.Str(staleLaunch["adapter_argv"]![0]));
    }

    [Fact]
    public void Prune_removes_orphaned_holder_folders_and_keeps_current_and_active_sessions()
    {
        var home = Path.Combine(_env.Dir, "home");
        var holderSrc = Program("holder-v2");
        var appSrc = StandaloneApp("app-v2");
        var currentHolder = HolderInstall.Ensure(home, holderSrc, "2.0.0").Path!;
        var currentApp = Assert.Single(HolderInstall.EnsureApp(home, [appSrc], "2.0.0")!);

        string MakeOldFolder(string key, string fileName)
        {
            var path = Path.Combine(home, "holder", key, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, key);
            return path;
        }

        var orphanDir = Path.GetDirectoryName(MakeOldFolder("1.0.0", "takt.exe"))!;
        var adapterExe = MakeOldFolder("1.1.0", "takt.exe");
        var mcpExe = MakeOldFolder("1.2.0", "takt.exe");
        var turnExe = MakeOldFolder("1.3.0", "takt.exe");
        var stoppedExe = MakeOldFolder("1.4.0", "takt.exe");

        HostedSessions.Write(new JsonObject
        {
            ["sid"] = "antigravity-00000001",
            ["tool"] = "antigravity",
            ["status"] = HostedSessions.Running,
            ["launch"] = new JsonObject
            {
                ["adapter_argv"] = new JsonArray(adapterExe, HolderInstall.CliAdapterCommand),
            },
        }, home);
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = "codex-00000002",
            ["tool"] = "codex",
            ["status"] = HostedSessions.Idle,
            ["launch"] = new JsonObject
            {
                ["mcp_servers"] = new JsonArray(new JsonObject { ["command"] = mcpExe }),
            },
        }, home);
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = "custom-00000003",
            ["tool"] = "custom",
            ["status"] = HostedSessions.Running,
            ["turn"] = new JsonObject
            {
                ["argv"] = new JsonArray(turnExe, "agent-host", "custom-00000003"),
            },
        }, home);
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = "antigravity-00000004",
            ["tool"] = "antigravity",
            ["status"] = HostedSessions.Stopped,
            ["launch"] = new JsonObject
            {
                ["adapter_argv"] = new JsonArray(stoppedExe, HolderInstall.CliAdapterCommand),
            },
        }, home);

        HolderInstall.Prune(home, holderSrc, [appSrc], "2.0.0");

        Assert.True(File.Exists(currentHolder));
        Assert.True(File.Exists(currentApp));
        Assert.False(Directory.Exists(orphanDir));
        Assert.True(File.Exists(adapterExe));
        Assert.True(File.Exists(mcpExe));
        Assert.True(File.Exists(turnExe));
        Assert.False(Directory.Exists(Path.GetDirectoryName(stoppedExe)!));

        HostedSessions.Update("antigravity-00000001", r => r["status"] = HostedSessions.Stopped, home);
        HostedSessions.Update("codex-00000002", r => r["status"] = HostedSessions.Stopped, home);
        HostedSessions.Update("custom-00000003", r => r["status"] = HostedSessions.Stopped, home);

        HolderInstall.Prune(home, holderSrc, [appSrc], "2.0.0");

        Assert.False(Directory.Exists(Path.GetDirectoryName(adapterExe)!));
        Assert.False(Directory.Exists(Path.GetDirectoryName(mcpExe)!));
        Assert.False(Directory.Exists(Path.GetDirectoryName(turnExe)!));
        Assert.True(File.Exists(currentHolder));
        Assert.True(File.Exists(currentApp));
    }

    private static JsonObject Row(long seq, int turn, string kind, JsonObject? fields = null)
    {
        var row = new JsonObject { ["v"] = 1, ["seq"] = seq, ["at"] = "2026-12-01T10:00:00Z", ["turn"] = turn, ["kind"] = kind };
        foreach (var (k, v) in fields ?? [])
        {
            row[k] = v?.DeepClone();
        }

        return row;
    }

    private static long N(JsonNode? n) => n?.GetValue<long>() ?? 0;

    [Fact]
    public void The_unified_log_shows_the_last_state_of_each_part_and_counts_only_ended_turns()
    {
        var sid = "opencode-0000abcd";
        HostedSessions.Write(new JsonObject { ["sid"] = sid, ["tool"] = "opencode", ["format"] = HolderEvents.Format, ["status"] = "running" });
        var rows = new[]
        {
            Row(1, 1, "turn_start", new JsonObject { ["model"] = "m" }),
            Row(2, 1, "user", new JsonObject { ["id"] = "u1", ["text"] = "go", ["source"] = "queue" }),
            Row(3, 1, "tool", new JsonObject { ["id"] = "t1", ["name"] = "shell", ["input"] = new JsonObject { ["command"] = "ls" }, ["status"] = "running" }),
            Row(4, 1, "tool", new JsonObject { ["id"] = "t1", ["name"] = "shell", ["input"] = new JsonObject { ["command"] = "ls" }, ["status"] = "done" }),
            Row(5, 1, "usage", new JsonObject { ["id"] = "s1", ["input"] = 10, ["output"] = 2, ["reasoning"] = 1, ["cache_read"] = 4, ["cache_write"] = 0 }),
            Row(6, 1, "text", new JsonObject { ["id"] = "x1", ["text"] = "first answer" }),
            Row(7, 1, "turn_end", new JsonObject { ["reason"] = "stop" }),
            // what fills the context is no usage: it changes no figure below
            Row(8, 1, "context", new JsonObject { ["id"] = "context", ["used"] = 5000, ["window"] = 200000, ["categories"] = new JsonArray(new JsonObject { ["key"] = "messages", ["tokens"] = 5000 }) }),
            Row(9, 2, "turn_start", new JsonObject { ["model"] = "m" }),
            Row(10, 2, "ask", new JsonObject { ["id"] = "per_1", ["ask_kind"] = "permission", ["text"] = "Run rm?", ["options"] = new JsonArray("once", "reject") }),
            Row(11, 2, "usage", new JsonObject { ["id"] = "s2", ["input"] = 99, ["output"] = 0, ["reasoning"] = 0, ["cache_read"] = 0, ["cache_write"] = 0 }),
        };
        File.WriteAllText(HostedSessions.EventLog(sid), string.Concat(rows.Select(r => AiflowJson.Line(r) + "\n")));

        var shown = HostedSessions.Shown(sid);
        Assert.Single(HostedSessions.Lines(sid), l => l.Show?.Contains("$ ls", StringComparison.Ordinal) == true); // replaced by id
        Assert.Contains("> go", shown);
        Assert.Contains("? Run rm? [once / reject]", shown);
        Assert.Equal("Run rm?", HostedSessions.LastWords(sid)); // the question waits for the user

        // the running turn is not counted yet; the input is counted without its cached part, as in the old log
        var usage = HostedSessions.TurnUsage(sid)!;
        Assert.Equal((6L, 3L, 4L), (usage["input"]!.GetValue<long>(), usage["output"]!.GetValue<long>(), usage["cache_read"]!.GetValue<long>()));
        var totals = HostedSessions.Totals(sid)!;
        Assert.Equal((6L, 3L, 4L), (N(totals.Models["m"]!["input"]), N(totals.Models["m"]!["output"]), N(totals.Models["m"]!["cache_read"])));
        Assert.Equal(10L, totals.LastInput);

        var talk = HostedSessions.Conversation(sid);
        Assert.Contains(talk, m => JsonRead.AsString(m["who"]) == "user" && JsonRead.AsString(m["text"]) == "go");
        Assert.Contains(talk, m => JsonRead.AsString(m["who"]) == "assistant" && JsonRead.AsString(m["text"]) == "first answer");
        Assert.All(talk.Where(m => JsonRead.AsString(m["who"]) == "user"), m => Assert.Equal("2026-12-01T10:00:00Z", JsonRead.AsString(m["at"])));
    }

    [Fact]
    public void Antigravity_multi_turn_usage_round_trips_with_exact_counts_and_built_in_cost()
    {
        var sid = "antigravity-0000c0de";
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "antigravity",
            ["format"] = HolderEvents.Format,
            ["model"] = "gemini-4-neon",
            ["status"] = HostedSessions.Idle,
        });
        var rows = new[]
        {
            Row(1, 1, "turn_start", new JsonObject { ["model"] = "gemini-4-neon" }),
            Row(2, 1, "usage", new JsonObject { ["id"] = "1:usage", ["input"] = 12026, ["output"] = 51, ["reasoning"] = 217, ["cache_read"] = 0, ["cache_write"] = 0, ["context"] = 12294, ["window"] = 1048576 }),
            Row(3, 1, "usage", new JsonObject { ["id"] = "1:usage", ["input"] = 37276, ["output"] = 279, ["reasoning"] = 921, ["cache_read"] = 20286, ["cache_write"] = 0, ["context"] = 13583, ["window"] = 1048576 }),
            Row(4, 1, "turn_end", new JsonObject { ["reason"] = "stop" }),
            Row(5, 2, "turn_start", new JsonObject { ["model"] = "gemini-4-neon" }),
            Row(6, 2, "usage", new JsonObject { ["id"] = "2:usage", ["input"] = 28207, ["output"] = 106, ["reasoning"] = 43, ["cache_read"] = 12003, ["cache_write"] = 0, ["context"] = 14236, ["window"] = 1048576 }),
            Row(7, 2, "turn_end", new JsonObject { ["reason"] = "stop" }),
        };
        File.WriteAllText(HostedSessions.EventLog(sid), string.Concat(rows.Select(r => AiflowJson.Line(r) + "\n")));

        var turnUsage = HostedSessions.TurnUsage(sid)!;
        Assert.Equal((33194L, 1349L, 32289L, 0L, 2L),
            (N(turnUsage["input"]), N(turnUsage["output"]), N(turnUsage["cache_read"]), N(turnUsage["cache_write"]), N(turnUsage["cycles"])));
        Assert.Equal("gemini-4-neon", JsonRead.AsString(turnUsage["model"]));

        var task = new JsonObject { ["usage"] = new JsonObject { [sid] = turnUsage } };
        var byModel = Usage.TaskUsage(task);
        var modelRow = (JsonObject)byModel["gemini-4-neon"]!;
        Assert.Equal((33194L, 1349L, 32289L, 0L),
            (N(modelRow["input"]), N(modelRow["output"]), N(modelRow["cache_read"]), N(modelRow["cache_write"])));
        Assert.Equal(32289.0 / (33194 + 32289) * 100.0, Usage.CacheHitRate(modelRow)!.Value, 6);

        var (builtInUsage, builtInTotal, unknown) = Prices.Priced(byModel, Prices.Table());
        var expectedBuiltIn = (33194 * 3.0 + 1349 * 15.0 + 32289 * 0.15) / 1_000_000;
        Assert.Equal(expectedBuiltIn, builtInUsage["gemini-4-neon"]!["cost"]!.GetValue<double>(), 9);
        Assert.Equal(expectedBuiltIn, builtInTotal, 9);
        Assert.Empty(unknown);

        var customPrices = new Dictionary<string, Price>(Prices.Table(), StringComparer.Ordinal)
        {
            ["gemini-4-neon"] = new(2.0, 10.0, 0.2),
        };
        var (pricedUsage, pricedTotal, known) = Prices.Priced(byModel, customPrices);
        var expected = (33194 * 2.0 + 1349 * 10.0 + 32289 * 0.2) / 1_000_000;
        Assert.Equal(expected, pricedUsage["gemini-4-neon"]!["cost"]!.GetValue<double>(), 9);
        Assert.Equal(expected, pricedTotal, 9);
        Assert.Empty(known);
    }

    [Fact]
    public void An_old_opencode_log_without_a_format_is_still_read_as_opencode_run_output()
    {
        var sid = "opencode-0000beef";
        HostedSessions.Write(new JsonObject { ["sid"] = sid, ["tool"] = "opencode", ["status"] = "idle" });
        JsonObject[] rows =
        [
            new() { ["aiflow"] = "turn", ["model"] = "m", ["prompt_at"] = "2026-11-01T10:00:00Z", ["prompt"] = "go" },
            new() { ["type"] = "step_start", ["sessionID"] = "ses_1", ["part"] = new JsonObject { ["type"] = "step-start" } },
            new() { ["type"] = "text", ["sessionID"] = "ses_1", ["part"] = new JsonObject { ["type"] = "text", ["text"] = "old answer" } },
            new()
            {
                ["type"] = "step_finish",
                ["sessionID"] = "ses_1",
                ["part"] = new JsonObject
                {
                    ["reason"] = "stop",
                    ["tokens"] = new JsonObject
                    {
                        ["input"] = 700, ["output"] = 100, ["reasoning"] = 50,
                        ["cache"] = new JsonObject { ["read"] = 200, ["write"] = 10 },
                    },
                },
            },
        ];
        File.WriteAllText(HostedSessions.EventLog(sid), string.Concat(rows.Select(r => AiflowJson.Line(r) + "\n")));

        Assert.False(HolderEvents.IsFormat(HostedSessions.Read(sid)));
        Assert.Contains(HostedSessions.Lines(sid), l => l.Talk == "old answer");
        var usage = HostedSessions.TurnUsage(sid)!;
        Assert.Equal((500L, 150L, 200L, 10L),
            (N(usage["input"]), N(usage["output"]), N(usage["cache_read"]), N(usage["cache_write"])));
        var totals = HostedSessions.Totals(sid)!;
        Assert.Equal(500L, N(totals.Models["m"]!["input"]));
        Assert.Equal(710L, totals.LastInput);
        Assert.Contains(HostedSessions.Conversation(sid), m => JsonRead.AsString(m["who"]) == "assistant" && JsonRead.AsString(m["text"]) == "old answer");
    }

    private FakeAgentCli Fake(string version = "1.19.5") =>
        new("opencode", _env.Dir, home: Path.Combine(_env.Dir, "home")) { OpencodeVersion = version };

    private ReviewerSpec Spec(string sid, params string[] folders) =>
        new(sid, "reviewer", "Only read.\n", folders, "m/x", "high", new Dictionary<string, string> { ["GH_TOKEN"] = "" }, _env.Dir);

    // the record of a reviewer session with its launch, as the queue writes it
    private string Reviewer(FakeAgentCli fake)
    {
        var sid = HostedSessions.NewSid("opencode");
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "opencode",
            ["cwd"] = _env.Dir,
            ["status"] = HostedSessions.Idle,
            ["launch_fixed"] = true,
            ["launch"] = ((HolderCli)fake.Cli).ReviewerLaunch(Spec(sid)),
        }, fake.Seams.Home);
        return sid;
    }

    [Fact]
    public void A_fixed_launch_survives_a_message_and_a_continue()
    {
        var fake = Fake();
        var cli = (HolderCli)fake.Cli;
        var sid = Reviewer(fake);

        Assert.Equal(sid, cli.Send(sid, "and this file?", "panel").Sid);
        Assert.Equal(sid, cli.Continue(sid).Sid);

        Assert.Equal(2, fake.Turns.Count);
        foreach (var launch in fake.Turns.Select(t => t["launch"]!))
        {
            Assert.Equal("m/x", JsonRead.Str(launch["model"]));
            Assert.Equal(HolderCli.DefaultIdleMinutes, JsonRead.Int(launch["idle_minutes"]));
        }
    }

    [Fact]
    public void HolderEvents_IsFormat_AcceptsBothTaktAndLegacyAiflowFormats()
    {
        Assert.Equal("takt-events/1", HolderEvents.Format);
        Assert.Equal("aiflow-events/1", HolderEvents.LegacyFormat);
        Assert.True(HolderEvents.IsFormat(new JsonObject { ["format"] = "takt-events/1" }));
        Assert.True(HolderEvents.IsFormat(new JsonObject { ["format"] = "aiflow-events/1" }));
        Assert.False(HolderEvents.IsFormat(new JsonObject { ["format"] = "other/1" }));
        Assert.False(HolderEvents.IsFormat(new JsonObject()));
        Assert.False(HolderEvents.IsFormat(null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_message_continues_a_failed_session(bool holderLives)
    {
        try
        {
            var fake = Fake();
            fake.KeepHolder = true;
            var cli = (HolderCli)fake.Cli;
            var sid = Reviewer(fake);
            cli.Send(sid, "go", "queue");
            if (!holderLives)
            {
                cli.Close(sid);
            }

            HostedSessions.Update(sid, r =>
            {
                r["status"] = HostedSessions.Failed;
                r["error"] = "API Error: Connection refused";
            }, fake.Seams.Home);

            Assert.Equal(sid, cli.Send(sid, "again", "panel").Sid);
            Assert.Equal(["go", "again"], fake.Turns.Select(t => JsonRead.Str(t["prompt"])));
            Assert.Null(JsonRead.AsString(HostedSessions.Read(sid, fake.Seams.Home)!["error"]));
        }
        finally
        {
        }
    }

    [Fact]
    public void Close_ends_a_live_holder_and_keeps_the_session()
    {
        var fake = Fake();
        fake.KeepHolder = true;
        var cli = (HolderCli)fake.Cli;
        var sid = Reviewer(fake);
        cli.Send(sid, "go", "queue");
        Assert.True(cli.Live(HostedSessions.Read(sid, fake.Seams.Home)!));

        Assert.Equal((true, null), cli.Close(sid));
        Assert.Equal("close", JsonRead.Str(Assert.Single(fake.Channel)["cmd"]));
        Assert.False(cli.Live(HostedSessions.Read(sid, fake.Seams.Home)!));

        Assert.Equal((true, null), cli.Close(sid)); // already closed: nothing to send
        Assert.Single(fake.Channel);
    }

    [Fact]
    public void A_resume_takes_the_model_of_the_settings_unless_the_user_chose_one_for_the_session()
    {
        var fake = Fake();
        var cli = (HolderCli)fake.Cli;
        LaunchSpec With(string model, string effort) => new() { Cwd = _env.Dir, Model = model, Effort = effort };
        (string? Model, string? Effort) Launched() =>
            (JsonRead.AsString(fake.Turns[^1]["launch"]!["model"]), JsonRead.AsString(fake.Turns[^1]["launch"]!["effort"]));
        var sid = HostedSessions.NewSid("opencode");
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "opencode",
            ["cwd"] = _env.Dir,
            ["status"] = HostedSessions.Idle,
            ["model"] = "acme/one",
            ["effort"] = "low",
        }, fake.Seams.Home);

        Assert.Equal(sid, cli.Resume(sid, "go", With("acme/two", "medium")).Sid);
        Assert.Equal(("acme/two", "medium"), Launched());

        Assert.Equal((true, null), cli.Model(sid, "acme/three", "high", "why"));
        Assert.Equal(sid, cli.Resume(sid, "go on", With("acme/two", "medium")).Sid);
        Assert.Equal(("acme/three", "high"), Launched());

        // the default of the CLI is a choice too
        Assert.Equal((true, null), cli.Model(sid, "", "", "why"));
        Assert.Equal(sid, cli.Resume(sid, "go on", With("acme/two", "medium")).Sid);
        Assert.Equal((null, null), Launched());
    }
}
