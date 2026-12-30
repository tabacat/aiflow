using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

[Collection(ProcessStateCollection.Name)]
public sealed class PluginHolderCliPart3Tests : IDisposable
{
    private readonly TempEnv _env = new();
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;
    private readonly string _root;

    public PluginHolderCliPart3Tests()
    {
        _root = Path.Combine(_env.Dir, "repo");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        _env.Dispose();
    }

    [Fact]
    public void PluginHolderCliPassesApi17SessionAndReviewFields()
    {
        var desc = new CliDescriptor(
            "cli-demo",
            "1.0.0",
            _env.Dir,
            "CliDemo.dll",
            Enabled: true,
            CliId: "demo",
            NameText: new CliText("Demo CLI", "Demo CLI"),
            Abbr: "Dm",
            DefaultOn: false,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(true, true, "holder", false, false, false, false, 500_000, ["write"], [], [], null),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: null);
        CliRegistry.Current = new CliRegistry([desc]);

        JsonObject? lastSessionPayload = null;
        JsonObject? lastReviewPayload = null;
        var bridge = new StubBridge((_, method, args) =>
        {
            if (method == "cli.prepare_session" && args is not null)
            {
                lastSessionPayload = (JsonObject)args.DeepClone();
            }
            else if (method == "cli.prepare_review" && args is not null)
            {
                lastReviewPayload = (JsonObject)args.DeepClone();
            }

            return new JsonObject
            {
                ["harness"] = "acp",
                ["serve_argv"] = new JsonArray("demo", "--acp"),
                ["acp"] = new JsonObject { ["name"] = "Demo CLI" },
            };
        });

        var seams = new HostedSeams
        {
            Home = _env.AiflowHome,
            Aiflow = () => ["dotnet", "/app/Aiflow.dll"],
            Holder = _ => ("/fake/aiflow-holder", null),
            Spawn = (_, _, _) => 9999,
        };
        var cli = new PluginHolderCli(_root, desc, seams, bridge);

        // Regular session: auto_approve_aiflow = true, permission_mode and aiflow_argv populated
        var (sid, err) = cli.Launch(new LaunchSpec { Name = "worker", Prompt = "hi", Mode = "acceptEdits" });
        Assert.NotNull(sid);
        Assert.Equal(string.Empty, err);
        Assert.NotNull(lastSessionPayload);
        Assert.Equal("acceptEdits", JsonRead.AsString(lastSessionPayload!["permission_mode"]));
        Assert.Equal(["dotnet", "/app/Aiflow.dll"], lastSessionPayload["aiflow_argv"]!.AsArray().Select(n => JsonRead.Str(n)));
        Assert.True(JsonRead.Truthy(lastSessionPayload["auto_approve_aiflow"]));

        // Agent run: auto_approve_aiflow = false
        var (runSid, runErr) = cli.Launch(new LaunchSpec
        {
            Name = "agent",
            Prompt = "hi",
            Mode = "acceptEdits",
            Run = new SessionRun(AgentAccess.Write, "task-1", "secret-1", 60),
        });
        Assert.NotNull(runSid);
        Assert.Equal(string.Empty, runErr);
        Assert.False(JsonRead.Truthy(lastSessionPayload!["auto_approve_aiflow"]));

        // Review: additional_dirs and aiflow_argv populated
        var extraDir = Path.Combine(_env.Dir, "extra");
        Directory.CreateDirectory(extraDir);
        var revLaunch = cli.ReviewerLaunch(new ReviewerSpec("rev-1", "reviewer", "review rules", [extraDir], "model", string.Empty,
            new Dictionary<string, string>(), _root));
        Assert.NotNull(revLaunch);
        Assert.NotNull(lastReviewPayload);
        Assert.Equal([extraDir], lastReviewPayload!["additional_dirs"]!.AsArray().Select(n => JsonRead.Str(n)));
        Assert.Equal(["dotnet", "/app/Aiflow.dll"], lastReviewPayload["aiflow_argv"]!.AsArray().Select(n => JsonRead.Str(n)));
    }

    [Fact]
    public void BuildLaunch_clears_fallback_effort_when_plugin_returns_empty_string()
    {
        var desc = new CliDescriptor(
            PluginId: "cli-antigravity",
            PluginVersion: "1.0.0",
            PluginFolder: "/tmp/cli-antigravity",
            PluginEntry: "CliAntigravity.dll",
            Enabled: true,
            CliId: "antigravity",
            NameText: new CliText("Antigravity", "Antigravity"),
            Abbr: "Ag",
            DefaultOn: false,
            InstallHintText: new CliText("install agy", "install agy"),
            SessionHintText: new CliText("", ""),
            Capabilities: new CliCapabilities(
                Session: true,
                Reviews: false,
                ReviewMode: "none",
                SteersMidTurn: true,
                Compact: false,
                Rewind: false,
                ResumesCrashed: true,
                DefaultWindow: 500_000,
                AgentAccess: ["write"],
                Efforts: ["low", "medium", "high"],
                FixedModels: [],
                ModelFormat: null),
            CoAuthor: new CliCoAuthor("Antigravity", "agy@example.com"),
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: null);

        CliRegistry.Current = new CliRegistry([desc]);

        var bridge = new StubBridge((_, method, _) =>
        {
            if (method == "cli.prepare_session")
            {
                return new JsonObject
                {
                    ["harness"] = "adapter",
                    ["adapter_argv"] = new JsonArray("aiflow", "cli-adapter"),
                    ["effort"] = "",
                };
            }

            return new JsonObject();
        });

        var seams = new HostedSeams
        {
            Home = _env.AiflowHome,
            Aiflow = () => ["dotnet", "/app/Aiflow.dll"],
            Holder = _ => ("/fake/aiflow-holder", null),
            Spawn = (_, _, _) => 9999,
        };

        var cli = new PluginHolderCli(_root, desc, seams, bridge);
        var (sid, err) = cli.Launch(new LaunchSpec
        {
            Name = "worker",
            Prompt = "hi",
            Effort = "minimal",
            Mode = "acceptEdits",
        });

        Assert.NotNull(sid);
        Assert.Equal(string.Empty, err);
        var record = HostedSessions.Read(sid!, _env.AiflowHome);
        Assert.NotNull(record);
        var launchJson = record!["launch"]!.AsObject();
        Assert.Null(launchJson["effort"]);
    }

    [Fact]
    public void PluginHolderCli_passes_original_aiflow_to_plugin_and_stages_adapter_argv()
    {
        var desc = new CliDescriptor(
            PluginId: "cli-antigravity",
            PluginVersion: "1.0.0",
            PluginFolder: "/tmp/cli-antigravity",
            PluginEntry: "CliAntigravity.dll",
            Enabled: true,
            CliId: "antigravity",
            NameText: new CliText("Antigravity", "Antigravity"),
            Abbr: "Ag",
            DefaultOn: false,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(
                Session: true,
                Reviews: false,
                ReviewMode: "none",
                SteersMidTurn: true,
                Compact: false,
                Rewind: false,
                ResumesCrashed: true,
                DefaultWindow: 500_000,
                AgentAccess: ["write"],
                Efforts: [],
                FixedModels: [],
                ModelFormat: null),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: null);
        CliRegistry.Current = new CliRegistry([desc]);

        var installDir = Path.Combine(_env.Dir, "install");
        Directory.CreateDirectory(installDir);
        var installExe = Path.Combine(installDir, "takt.exe");
        File.WriteAllText(installExe, "single-file-takt");

        JsonObject? receivedPayload = null;
        var bridge = new StubBridge((_, method, args) =>
        {
            if (method == "cli.prepare_session" && args is not null)
            {
                receivedPayload = (JsonObject)args.DeepClone();
                var aiflowExe = JsonRead.Str(args["aiflow_exe"]);
                return new JsonObject
                {
                    ["harness"] = "adapter",
                    ["adapter_argv"] = new JsonArray(aiflowExe, Aiflow.Tools.Holder.HolderInstall.CliAdapterCommand, "--plugin", "cli-antigravity"),
                };
            }

            return new JsonObject();
        });

        var seams = new HostedSeams
        {
            Home = _env.AiflowHome,
            Aiflow = () => [installExe],
            Holder = _ => ("/fake/takt-holder", null),
            Spawn = (_, _, _) => 9999,
        };

        var cli = new PluginHolderCli(_root, desc, seams, bridge);
        var (sid, err) = cli.Launch(new LaunchSpec { Name = "worker", Prompt = "hi", Mode = "acceptEdits" });

        Assert.NotNull(sid);
        Assert.Equal(string.Empty, err);
        Assert.NotNull(receivedPayload);
        Assert.Equal(installExe, JsonRead.Str(receivedPayload!["aiflow_exe"]));
        Assert.Equal([installExe], receivedPayload["aiflow_argv"]!.AsArray().Select(n => JsonRead.Str(n)));

        var record = HostedSessions.Read(sid!, _env.AiflowHome);
        Assert.NotNull(record);
        var adapterExe = JsonRead.Str(record!["launch"]!["adapter_argv"]![0]);
        Assert.NotEqual(installExe, adapterExe);
        Assert.StartsWith(Path.Combine(_env.AiflowHome, "holder") + Path.DirectorySeparatorChar, adapterExe);
        Assert.True(File.Exists(adapterExe));
    }

    private sealed class StubBridge(Func<string, string, JsonObject?, JsonObject?> handler) : ICliPluginBridge
    {
        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? args = null, CancellationToken cancellation = default) =>
            Task.FromResult(handler(pluginId, method, args));
    }
}
