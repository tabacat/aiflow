using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Service.Actions;
using Aiflow.Service.CliTools;
using Aiflow.Service.Harness;
using Aiflow.Service.Limits;
using Aiflow.Service.Plugins;
using Aiflow.Tools.Sessions;
using Xunit;

namespace Aiflow.Service.Tests;

public sealed class CliPluginServiceTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "aiflow-svc-cli-" + Guid.NewGuid().ToString("N"));
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;
    private readonly ICliPluginBridge? _prevBridge = CliBridge.Current;

    public CliPluginServiceTests() => Directory.CreateDirectory(_home);

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        CliBridge.Current = _prevBridge;
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    private sealed class CountingBridge(Func<string, string, JsonObject?, JsonObject?> handler) : ICliPluginBridge
    {
        public int Calls { get; private set; }

        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(handler(pluginId, method, payload));
        }
    }

    private static CliDescriptor MakePi(bool pluginInstall = false, bool pluginUpdate = false, bool mcpInstall = false) => new(
        PluginId: "cli-pi",
        PluginVersion: "1.0.0",
        PluginFolder: "/tmp/cli-pi/versions/1.0.0",
        PluginEntry: "CliPi.dll",
        Enabled: true,
        CliId: "pi",
        NameText: new CliText("Агент Pi", "Pi Agent"),
        Abbr: "PI",
        DefaultOn: true,
        InstallHintText: new CliText("npm i -g pi", "npm i -g pi"),
        SessionHintText: new CliText("Подсказка Pi", "Pi hint"),
        Capabilities: new CliCapabilities(
            Session: true,
            Reviews: true,
            ReviewMode: "holder",
            SteersMidTurn: true,
            Compact: true,
            Rewind: true,
            ResumesCrashed: true,
            DefaultWindow: 200_000,
            AgentAccess: ["read", "write"],
            Efforts: ["low", "high"],
            FixedModels: [],
            ModelFormat: "provider/model"),
        CoAuthor: null,
        Preamble: null,
        PreamblePath: null,
        Hooks: null,
        Harnesses: [new CliHarnessDescriptor("pi", new CliText("Pi", "Pi"), new CliText("", ""), null, null, pluginInstall, pluginUpdate, mcpInstall, "pi plugin install")],
        Limits: new CliLimitsDescriptor("pi", new CliText("Pi Cloud", "Pi Cloud"), new CliText("Источник Pi", "Pi Source"), ["day"]));

    [Fact]
    public void PluginHarness_reflects_strict_opt_in_flags()
    {
        var descDefault = MakePi();
        var hDefault = new PluginHarness(descDefault, descDefault.Harnesses[0], new HarnessEnv { AiflowHome = () => _home });
        Assert.False(hDefault.SupportsPluginInstall);
        Assert.False(hDefault.SupportsPluginUpdate);
        Assert.False(hDefault.SupportsMcpInstall);

        var descFull = MakePi(pluginInstall: true, pluginUpdate: true, mcpInstall: true);
        var hFull = new PluginHarness(descFull, descFull.Harnesses[0], new HarnessEnv { AiflowHome = () => _home });
        Assert.True(hFull.SupportsPluginInstall);
        Assert.True(hFull.SupportsPluginUpdate);
        Assert.True(hFull.SupportsMcpInstall);
    }

    [Fact]
    public void CliDetector_caches_plugin_detect_within_ttl_and_emits_uniform_metadata()
    {
        var desc = MakePi(pluginInstall: true, pluginUpdate: true);
        CliRegistry.Current = new CliRegistry([desc]);
        var bridge = new CountingBridge((_, method, _) => method switch
        {
            "cli.detect" => new JsonObject { ["installed"] = true, ["signed_in"] = true, ["version"] = "2.0.0", ["executable"] = "/usr/bin/pi" },
            "cli.models" => new JsonObject { ["models"] = new JsonArray(new JsonObject { ["id"] = "pi/fast", ["name"] = "Pi Fast" }) },
            _ => new JsonObject(),
        });
        CliBridge.Current = bridge;

        var detector = new CliDetector(new ServiceSeams { Which = _ => null });
        var first = detector.Row("pi", models: true)!;
        var callsAfterFirst = bridge.Calls;
        var second = detector.Row("pi", models: true)!;

        Assert.Equal(callsAfterFirst, bridge.Calls);
        Assert.Equal("ok", JsonRead.AsString(first["state"]));
        Assert.Equal("cli-pi", JsonRead.AsString(first["plugin_id"]));
        Assert.True(JsonRead.Truthy(first["plugin_installed"]));
        Assert.Equal("provider/model", JsonRead.AsString(first["model_format"]));
        Assert.Equal("Pi Fast", JsonRead.AsString((first["model_labels"] as JsonObject)?["pi/fast"]));
        Assert.Equal("ok", JsonRead.AsString(second["state"]));
    }

    [Fact]
    public void PluginStore_CatalogSeeded_and_ActivePluginFolders_retention_work()
    {
        var store = new PluginStore(_home);
        Assert.False(store.Read().CatalogSeeded);

        store.Change(f => f with { CatalogSeeded = true, Sources = [AppPlugins.OfficialCatalog] });
        Assert.True(store.Read().CatalogSeeded);

        // Removing the official catalog keeps CatalogSeeded = true
        store.Change(f => f with { Sources = [] });
        Assert.True(store.Read().CatalogSeeded);
        Assert.Empty(store.Read().Sources);

        // ActivePluginFolders shields non-stopped hosted sessions
        var verDir = Path.Combine(_home, "app-plugins", "cli-pi", "versions", "1.0.0-abc");
        Directory.CreateDirectory(verDir);
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = "pi-11111111",
            ["tool"] = "pi",
            ["status"] = HostedSessions.Running,
            ["launch"] = new JsonObject { ["plugin_folder"] = verDir },
        }, _home);

        var active = PluginStore.ActivePluginFolders(_home);
        Assert.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(verDir)), active);
    }

    [Fact]
    public void LimitStates_emits_localized_source_label_and_MachineSettings_exposes_limits_providers()
    {
        CliRegistry.Current = new CliRegistry([MakePi()]);
        var data = new ProviderData("pi", "Pi Cloud", "Pro", "plugin:cli-pi", "ok", null, DateTimeOffset.UtcNow,
            [new LimitWindowData("day", 42, DateTimeOffset.UtcNow.AddHours(4))], SourceLabel: "Pi Source");
        var rendered = LimitStates.Provider(data, DateTimeOffset.UtcNow, 90);
        Assert.Equal("Pi Source", JsonRead.AsString(rendered["source_label"]));

        var settings = MachineSettingsActions.MachineSettings(new JsonObject());
        var providers = (settings["limits_providers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        Assert.Contains(providers, p => JsonRead.AsString(p["id"]) == "pi");
    }
}
