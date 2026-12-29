using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;
using Xunit;

namespace Aiflow.Tools.Tests;

[Collection(ProcessStateCollection.Name)]
public sealed class PluginHolderCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiflow-phc-" + Guid.NewGuid().ToString("N"));
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;

    public PluginHolderCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private sealed class FakeBridge(Func<string, string, JsonObject?, JsonObject?> handler) : ICliPluginBridge
    {
        public List<(string PluginId, string Method, JsonObject? Payload)> Calls { get; } = [];

        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default)
        {
            Calls.Add((pluginId, method, payload?.DeepClone().AsObject()));
            return Task.FromResult(handler(pluginId, method, payload));
        }
    }

    private CliDescriptor MakeDesc(
        string pluginDir,
        string? preamblePath = null,
        bool session = true,
        bool reviews = true,
        string reviewMode = "holder",
        bool steers = false,
        bool compact = true,
        bool rewind = false,
        bool resumesCrashed = true,
        int defaultWindow = 150_000,
        bool fixedWindow = false) => new(
            PluginId: "cli-pi",
            PluginVersion: "1.2.3",
            PluginFolder: pluginDir,
            PluginEntry: "CliPi.dll",
            Enabled: true,
            CliId: "pi",
            NameText: new CliText("Pi", "Pi"),
            Abbr: "PI",
            DefaultOn: true,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(
                Session: session,
                Reviews: reviews,
                ReviewMode: reviewMode,
                SteersMidTurn: steers,
                Compact: compact,
                Rewind: rewind,
                ResumesCrashed: resumesCrashed,
                DefaultWindow: defaultWindow,
                AgentAccess: ["read", "write"],
                Efforts: ["low", "high"],
                FixedModels: [],
                ModelFormat: "provider/model",
                FixedWindow: fixedWindow),
            CoAuthor: null,
            Preamble: preamblePath is null ? null : "preamble.md",
            PreamblePath: preamblePath,
            Hooks: null,
            Harnesses: [],
            Limits: null);

    [Fact]
    public void LegacyEvents_reads_archival_logs_without_plugins_or_catalog()
    {
        var reader = LegacyEvents.For("opencode");
        var lines = reader.Lines([
            new JsonObject { ["type"] = "text", ["sessionID"] = "s1", ["part"] = new JsonObject { ["text"] = "hello legacy" } },
        ]).ToList();
        Assert.Single(lines);
        Assert.Equal("hello legacy", lines[0].Talk);
    }

    [Fact]
    public void PluginHolderCli_loads_preamble_merges_review_env_and_writes_retention_metadata()
    {
        var pluginDir = Path.Combine(_dir, "plugin");
        Directory.CreateDirectory(pluginDir);
        var preamblePath = Path.Combine(pluginDir, "preamble.md");
        File.WriteAllText(preamblePath, "PI PREAMBLE FROM PLUGIN");

        var desc = MakeDesc(pluginDir, preamblePath);
        var bridge = new FakeBridge((_, method, _) => method switch
        {
            "cli.prepare_review" => new JsonObject
            {
                ["harness"] = "adapter",
                ["adapter_argv"] = new JsonArray("pi-adapter"),
                ["env"] = new JsonObject { ["PI_TEST"] = "1" },
            },
            _ => new JsonObject { ["harness"] = "adapter", ["adapter_argv"] = new JsonArray("pi-adapter") },
        });

        var cli = new PluginHolderCli(_dir, desc, new HostedSeams { Home = _dir, Aiflow = () => ["aiflow"] }, bridge);
        Assert.Equal("pi", cli.Tool);
        Assert.False(cli.SteersMidTurn);

        var reviewLaunch = cli.ReviewerLaunch(new ReviewerSpec(
            "pi-12345678", "reviewer", "Review instructions", [], "pi/fast", "high",
            new Dictionary<string, string> { ["GH_TOKEN"] = "tok-123" }, _dir, new Dictionary<string, string>()));
        Assert.NotNull(reviewLaunch);
        Assert.Equal(pluginDir, JsonRead.AsString(reviewLaunch!["plugin_folder"]));
        Assert.Equal("cli-pi", JsonRead.AsString(reviewLaunch["plugin_id"]));
        Assert.Equal("1.2.3", JsonRead.AsString(reviewLaunch["plugin_version"]));
        Assert.Equal("PI PREAMBLE FROM PLUGIN", JsonRead.AsString(bridge.Calls[0].Payload?["preface"]));
        Assert.Equal("tok-123", JsonRead.AsString((bridge.Calls[0].Payload?["extra_env"] as JsonObject)?["GH_TOKEN"]));
        Assert.Equal("tok-123", JsonRead.AsString((reviewLaunch["env"] as JsonObject)?["GH_TOKEN"]));
    }

    [Fact]
    public void PluginHolderCli_enforces_compact_rewind_window_mcp_exclude_paths_and_oneshot_review()
    {
        var pluginDir = Path.Combine(_dir, "plugin2");
        Directory.CreateDirectory(pluginDir);
        var desc = MakeDesc(pluginDir, reviewMode: "oneshot", compact: false, rewind: false, defaultWindow: 160_000, fixedWindow: true);
        CliRegistry.Current = new CliRegistry([desc]);
        var excluded = new List<string>();
        var seams = new HostedSeams
        {
            Home = _dir,
            Aiflow = () => ["aiflow"],
            Holder = _ => ("fake-holder", null),
            Spawn = (_, _, _) => 99999,
            Alive = _ => true,
            Run = (argv, _, _, _) =>
            {
                if (argv.Contains("ls-files"))
                {
                    return new ProcessResult(argv, 1, string.Empty, string.Empty);
                }

                if (argv.Contains("--git-common-dir"))
                {
                    var gitDir = Path.Combine(_dir, ".git");
                    Directory.CreateDirectory(Path.Combine(gitDir, "info"));
                    excluded.Add(gitDir);
                    return new ProcessResult(argv, 0, ".git", string.Empty);
                }

                return new ProcessResult(argv, 0, string.Empty, string.Empty);
            },
        };

        var bridge = new FakeBridge((_, method, _) => method switch
        {
            "cli.prepare_review" => new JsonObject
            {
                ["harness"] = "oneshot",
                ["serve_argv"] = new JsonArray("pi", "--review"),
                ["env"] = new JsonObject { ["PI_REVIEW"] = "yes" },
                ["exclude_paths"] = new JsonArray(".pi/tmp.json"),
            },
            _ => new JsonObject
            {
                ["harness"] = "adapter",
                ["adapter_argv"] = new JsonArray("pi-adapter"),
                ["exclude_paths"] = new JsonArray(".pi/session.json"),
            },
        });

        var cli = new PluginHolderCli(_dir, desc, seams, bridge);
        // Launch with SessionRun attaches MCP server and sets OwnWindow/compact/rewind flags
        var (sid, launchErr) = cli.Launch(new LaunchSpec
        {
            Name = "test",
            Cwd = _dir,
            Prompt = "hello",
            Run = new SessionRun("read", "task-1", "secret-1", 60),
        });
        Assert.Equal(string.Empty, launchErr);
        Assert.NotNull(sid);

        var record = HostedSessions.Read(sid!, _dir)!;
        Assert.Equal(160_000, JsonRead.Int(record["window"]));
        Assert.False(JsonRead.Truthy(record["compact"]));
        Assert.False(JsonRead.Truthy(record["rewind"]));

        // Window change is refused when compact == false
        var (winOk, winErr) = cli.Window(sid!, 100_000);
        Assert.False(winOk);
        Assert.NotNull(winErr);

        // MCP server was forwarded in cli.prepare_session
        var prepCall = bridge.Calls.First(c => c.Method == "cli.prepare_session");
        var mcpServers = prepCall.Payload?["mcp_servers"] as JsonArray;
        Assert.NotNull(mcpServers);
        Assert.Single(mcpServers!);

        // exclude_paths wrote .git/info/exclude
        var excludeFile = Path.Combine(_dir, ".git", "info", "exclude");
        Assert.True(File.Exists(excludeFile));
        Assert.Contains("/.pi/session.json", File.ReadAllText(excludeFile));

        // One-shot review returns serve_argv + merged env
        var (launch, serveArgv, env, err) = cli.PrepareOneShotReview(new ReviewerSpec(
            "pi-rev1", "reviewer", "rules", [], "pi/fast", "low",
            new Dictionary<string, string> { ["GH_TOKEN"] = "gh-tok" }, _dir, new Dictionary<string, string>()));
        Assert.Null(err);
        Assert.Null(launch);
        Assert.Equal(["pi", "--review"], serveArgv);
        Assert.Equal("yes", JsonRead.AsString(env?["PI_REVIEW"]));
        Assert.Equal("gh-tok", JsonRead.AsString(env?["GH_TOKEN"]));
    }

    [Fact]
    public void SessionClis_For_refuses_reviews_only_plugin_while_HostedFor_finds_it()
    {
        var reviewsOnly = MakeDesc(_dir, session: false, reviews: true, reviewMode: "holder");
        CliRegistry.Current = new CliRegistry([reviewsOnly]);

        Assert.NotNull(SessionClis.HostedFor("pi", _dir));
        var clis = SessionClis.ForRoot(_dir, new HostedSeams { Home = _dir });
        Assert.Throws<AiflowError>(() => clis.For("pi"));
    }

    [Fact]
    public void PluginHolderCli_ResumesCrashed_marks_crashed_sessions_and_Edit_gates_rewind()
    {
        var pluginDir = Path.Combine(_dir, "plugin");
        Directory.CreateDirectory(pluginDir);

        var bridge = new FakeBridge((_, _, _) => new JsonObject
        {
            ["harness"] = "adapter",
            ["adapter_argv"] = new JsonArray("pi-adapter"),
        });

        // 1. ResumesCrashed: true marks crashed_mark on dead session, false does not
        var descResume = MakeDesc(pluginDir, resumesCrashed: true, rewind: true);
        var descNoResume = MakeDesc(pluginDir, resumesCrashed: false, rewind: false);
        var deadSeams = new HostedSeams { Home = _dir, Aiflow = () => ["aiflow"], Holder = _ => ("fake-holder", null), Alive = _ => false, Watched = _ => false };
        var normRoot = ClaudeEnv.NormCase(Path.GetFullPath(_dir));

        var sidResume = "pi-aaaaaaaa";
        HostedSessions.Write(new JsonObject { ["sid"] = sidResume, ["tool"] = "pi", ["root"] = normRoot, ["cwd"] = _dir, ["status"] = HostedSessions.Running, ["pid"] = 99991 }, _dir);
        var cliResume = new PluginHolderCli(_dir, descResume, deadSeams, bridge);
        _ = cliResume.Sessions();
        Assert.True(JsonRead.Truthy(HostedSessions.Read(sidResume, _dir)?[HostedSessions.CrashedMark]));

        var sidNoResume = "pi-bbbbbbbb";
        HostedSessions.Write(new JsonObject { ["sid"] = sidNoResume, ["tool"] = "pi", ["root"] = normRoot, ["cwd"] = _dir, ["status"] = HostedSessions.Running, ["pid"] = 99992 }, _dir);
        var cliNoResume = new PluginHolderCli(_dir, descNoResume, deadSeams, bridge);
        _ = cliNoResume.Sessions();
        Assert.False(JsonRead.Truthy(HostedSessions.Read(sidNoResume, _dir)?[HostedSessions.CrashedMark]));

        // 2. HolderCli.Edit downgrades rewind to correction (Edits.Ref == null) when record["rewind"] is false, and preserves Ref when true
        var spawnSeams = new HostedSeams
        {
            Home = _dir,
            Aiflow = () => ["aiflow"],
            Holder = _ => ("fake-holder", null),
            Spawn = (_, _, _) => 99999,
            Alive = _ => true,
        };
        CliRegistry.Current = new CliRegistry([descNoResume]);
        var sidNoRewind = "pi-cccccccc";
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sidNoRewind,
            ["tool"] = "pi",
            ["cwd"] = _dir,
            ["status"] = HostedSessions.Idle,
            ["rewind"] = false,
            ["edit"] = new JsonObject { ["turn"] = 1, ["ref"] = "commit-1" },
        }, _dir);
        var (editNoRewindSid, editNoRewindErr) = new PluginHolderCli(_dir, descNoResume, spawnSeams, bridge).Edit(sidNoRewind, 1, "fixed prompt");
        Assert.Equal(string.Empty, editNoRewindErr);
        Assert.Equal(sidNoRewind, editNoRewindSid);
        var pendingNoRewind = HolderStart.Pending(HostedSessions.Read(sidNoRewind, _dir)!);
        Assert.Single(pendingNoRewind);
        Assert.Null(pendingNoRewind[0].Edits?.Ref);

        CliRegistry.Current = new CliRegistry([descResume]);
        var sidWithRewind = "pi-dddddddd";
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sidWithRewind,
            ["tool"] = "pi",
            ["cwd"] = _dir,
            ["status"] = HostedSessions.Idle,
            ["rewind"] = true,
            ["edit"] = new JsonObject { ["turn"] = 1, ["ref"] = "commit-1" },
        }, _dir);
        var (editRewindSid, editRewindErr) = new PluginHolderCli(_dir, descResume, spawnSeams, bridge).Edit(sidWithRewind, 1, "rewound prompt");
        Assert.Equal(string.Empty, editRewindErr);
        Assert.Equal(sidWithRewind, editRewindSid);
        var pendingRewind = HolderStart.Pending(HostedSessions.Read(sidWithRewind, _dir)!);
        Assert.Single(pendingRewind);
        Assert.Equal("commit-1", pendingRewind[0].Edits?.Ref);
    }
}
