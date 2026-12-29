using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Queue.Review;
using Aiflow.Tools.Sessions;
using Xunit;

namespace Aiflow.Queue.Tests;

[Collection(ProcessStateCollection.Name)]
public sealed class PluginReviewRoutingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiflow-qrev-" + Guid.NewGuid().ToString("N"));
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;
    private readonly ICliPluginBridge? _prevBridge = CliBridge.Current;

    public PluginReviewRoutingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        CliBridge.Current = _prevBridge;
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private sealed class FakeBridge(Func<string, string, JsonObject?, JsonObject?> handler) : ICliPluginBridge
    {
        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default) =>
            Task.FromResult(handler(pluginId, method, payload));
    }

    private static CliDescriptor MakePi(bool reviews = true, string reviewMode = "oneshot") => new(
        PluginId: "cli-pi",
        PluginVersion: "1.0.0",
        PluginFolder: "/tmp/cli-pi",
        PluginEntry: "CliPi.dll",
        Enabled: true,
        CliId: "pi",
        NameText: new CliText("Pi", "Pi"),
        Abbr: "PI",
        DefaultOn: true,
        InstallHintText: null,
        SessionHintText: null,
        Capabilities: new CliCapabilities(true, reviews, reviewMode, true, true, true, true, 200_000, ["read", "write"], ["low", "high"], [], "provider/model"),
        CoAuthor: null,
        Preamble: null,
        PreamblePath: null,
        Hooks: null,
        Harnesses: [],
        Limits: null);

    [Fact]
    public void OneShotCommand_builds_plugin_serve_argv_with_merged_env()
    {
        CliRegistry.Current = new CliRegistry([MakePi(reviews: true, reviewMode: "oneshot")]);
        CliBridge.Current = new FakeBridge((_, method, _) => method == "cli.prepare_review"
            ? new JsonObject
            {
                ["harness"] = "oneshot",
                ["serve_argv"] = new JsonArray("pi", "review", "--json"),
                ["env"] = new JsonObject { ["PI_MODE"] = "review" },
            }
            : null);

        var promptFile = Path.Combine(_dir, "prompt.md");
        var run = OneShotCommand.Build(
            new ReviewerTool("pi", "Pi", string.Empty, "high"),
            "review this PR",
            "pi/fast",
            promptFile,
            home: _dir,
            cwd: _dir,
            overlayEnv: new Dictionary<string, string> { ["GH_TOKEN"] = "bot-tok" });

        Assert.Equal(["pi", "review", "--json"], run.Argv);
        Assert.Equal("review this PR", run.Stdin);
        Assert.NotNull(run.Env);
        Assert.Equal("review", run.Env!["PI_MODE"]);
        Assert.Equal("bot-tok", run.Env["GH_TOKEN"]);
    }

    [Fact]
    public void ReviewerTools_Resolve_reports_missing_or_disabled_plugin()
    {
        CliRegistry.Current = new CliRegistry([MakePi(reviews: true)]);
        var disabledGlobal = new JsonObject
        {
            [GlobalSettings.DefaultReviewerTool] = "pi",
            [GlobalSettings.ToolsKey] = new JsonObject { ["pi"] = new JsonObject { ["enabled"] = false } },
        };

        var (tool, error) = ReviewerTools.Resolve(new JsonObject(), _ => null, () => null, globalConfig: disabledGlobal);
        Assert.Null(tool);
        Assert.NotNull(error);

        var missingGlobal = new JsonObject { [GlobalSettings.DefaultReviewerTool] = "nonexistent-cli" };
        var (missingTool, missingError) = ReviewerTools.Resolve(new JsonObject(), _ => null, () => null, globalConfig: missingGlobal);
        Assert.Null(missingTool);
        Assert.NotNull(missingError);
        Assert.Contains("nonexistent-cli", missingError);
    }

    [Fact]
    public void Reviewer_ReviewerHolder_routes_holder_mode_plugin_and_prepares_launch()
    {
        CliRegistry.Current = new CliRegistry([MakePi(reviews: true, reviewMode: "holder")]);
        CliBridge.Current = new FakeBridge((_, method, _) => method == "cli.prepare_review"
            ? new JsonObject
            {
                ["harness"] = "adapter",
                ["adapter_argv"] = new JsonArray("pi-adapter", "--review"),
                ["env"] = new JsonObject { ["PI_HOLDER"] = "yes" },
            }
            : null);

        var runner = new ReviewRunner("gh", "opencode", null, _dir);
        var ctx = new ReviewContext
        {
            BaseBranch = "master",
            Tool = new ReviewerTool("pi", "Pi", string.Empty, "high"),
            Root = _dir,
        };

        var holder = Reviewer.ReviewerHolder(runner, ctx, new HostedSeams { Home = _dir, Aiflow = () => ["aiflow"] });
        var pluginHolder = Assert.IsType<PluginHolderCli>(holder);

        var launch = pluginHolder.PrepareReviewerLaunch(new ReviewerSpec(
            "pi-rev00001", "reviewer", "Review this PR", [], "pi/fast", "high",
            new Dictionary<string, string> { ["GH_TOKEN"] = "tok-holder" }, _dir, new Dictionary<string, string>()));
        Assert.NotNull(launch);
        Assert.Equal("adapter", JsonRead.AsString(launch!["harness"]));
        Assert.Equal("/tmp/cli-pi", JsonRead.AsString(launch["plugin_folder"]));
        var env = launch["env"] as JsonObject;
        Assert.Equal("yes", JsonRead.AsString(env?["PI_HOLDER"]));
        Assert.Equal("tok-holder", JsonRead.AsString(env?["GH_TOKEN"]));
    }
}
