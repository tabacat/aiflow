using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;
using Xunit;

namespace Aiflow.Tools.Tests;

public sealed class PluginHolderCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiflow-phc-" + Guid.NewGuid().ToString("N"));

    public PluginHolderCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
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
    public void PluginHolderCli_loads_preamble_from_plugin_folder_and_enforces_capabilities()
    {
        var pluginDir = Path.Combine(_dir, "plugin");
        Directory.CreateDirectory(pluginDir);
        var preamblePath = Path.Combine(pluginDir, "preamble.md");
        File.WriteAllText(preamblePath, "PI PREAMBLE FROM PLUGIN");

        var desc = new CliDescriptor(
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
                Session: true,
                Reviews: true,
                ReviewMode: "holder",
                SteersMidTurn: false,
                Compact: true,
                Rewind: false,
                ResumesCrashed: true,
                DefaultWindow: 150_000,
                AgentAccess: ["read", "write"],
                Efforts: ["low", "high"],
                FixedModels: [],
                ModelFormat: "provider/model"),
            CoAuthor: null,
            Preamble: "preamble.md",
            PreamblePath: preamblePath,
            Hooks: null,
            Harnesses: [],
            Limits: null);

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
            new Dictionary<string, string>(), _dir, new Dictionary<string, string>()));
        Assert.NotNull(reviewLaunch);
        Assert.Equal(pluginDir, JsonRead.AsString(reviewLaunch!["plugin_folder"]));
        Assert.Equal("cli-pi", JsonRead.AsString(reviewLaunch["plugin_id"]));
        Assert.Equal("1.2.3", JsonRead.AsString(reviewLaunch["plugin_version"]));
        Assert.Equal("PI PREAMBLE FROM PLUGIN", JsonRead.AsString(bridge.Calls[0].Payload?["preface"]));
    }
}
