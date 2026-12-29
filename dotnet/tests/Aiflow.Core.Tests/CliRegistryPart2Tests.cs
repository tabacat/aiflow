using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Xunit;

namespace Aiflow.Core.Tests;

[Collection(LanguageCollection.Name)]
public sealed class CliRegistryPart2Tests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "aiflow-clireg-" + Guid.NewGuid().ToString("N"));
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;

    public CliRegistryPart2Tests() => Directory.CreateDirectory(_home);

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    private static CliDescriptor MakePi(bool enabled = true, bool defaultOn = true, bool reviews = true) => new(
        PluginId: "cli-pi",
        PluginVersion: "1.0.0",
        PluginFolder: "/tmp/cli-pi/versions/1.0.0",
        PluginEntry: "CliPi.dll",
        Enabled: enabled,
        CliId: "pi",
        NameText: new CliText("Агент Pi", "Pi Agent"),
        Abbr: "PI",
        DefaultOn: defaultOn,
        InstallHintText: new CliText("npm i -g pi", "npm i -g pi"),
        SessionHintText: new CliText("Подсказка Pi", "Pi hint"),
        Capabilities: new CliCapabilities(
            Session: true,
            Reviews: reviews,
            ReviewMode: reviews ? "holder" : "none",
            SteersMidTurn: true,
            Compact: true,
            Rewind: false,
            ResumesCrashed: true,
            DefaultWindow: 128_000,
            AgentAccess: ["read", "write"],
            Efforts: ["low", "high"],
            FixedModels: [],
            ModelFormat: "provider/model"),
        CoAuthor: new CliCoAuthor("Pi", "pi@example.com"),
        Preamble: "preamble.md",
        PreamblePath: "/tmp/cli-pi/versions/1.0.0/preamble.md",
        Hooks: new CliHooks(["prompt"], true),
        Harnesses: [new CliHarnessDescriptor("pi", new CliText("Pi", "Pi"), new CliText("", ""), null, null, true, true, true, null)],
        Limits: new CliLimitsDescriptor("pi", new CliText("Pi Cloud", "Pi Cloud"), new CliText("API Pi", "Pi API"), ["day", "week"]));

    [Fact]
    public void FindCollision_detects_cli_id_and_harness_id_conflicts()
    {
        var reg = new CliRegistry([MakePi()]);
        Assert.Null(reg.FindCollision("cli-pi", "pi", ["pi"]));
        Assert.NotNull(reg.FindCollision("other-plugin", "pi", ["other"]));
        Assert.NotNull(reg.FindCollision("other-plugin", "other", ["pi"]));
        Assert.Null(reg.FindCollision("other-plugin", "other", ["other-h"]));
    }

    [Fact]
    public void ResolveDefaultTool_follows_priority_and_respects_disabled_tools()
    {
        var reg = new CliRegistry([MakePi()]);

        // 1. Explicit global default wins
        var explicitGlobal = new JsonObject { [GlobalSettings.DefaultTool] = "codex", [GlobalSettings.DefaultReviewerTool] = "pi" };
        Assert.Equal("codex", CliRegistry.ResolveDefaultTool(explicitGlobal, null, forReviewer: false, reg));
        Assert.Equal("pi", CliRegistry.ResolveDefaultTool(explicitGlobal, null, forReviewer: true, reg));

        // 2. Enabled capable plugin wins over built-ins
        Assert.Equal("pi", CliRegistry.ResolveDefaultTool(null, null, forReviewer: false, reg));
        Assert.Equal("pi", CliRegistry.ResolveDefaultTool(null, null, forReviewer: true, reg));

        // 3. Disabled plugin is skipped in auto-selection
        var piDisabled = new JsonObject { ["pi"] = new JsonObject { ["enabled"] = false } };
        Assert.Equal(CliCatalog.Claude, CliRegistry.ResolveDefaultTool(null, piDisabled, forReviewer: false, reg));
        Assert.Equal(CliCatalog.Opencode, CliRegistry.ResolveDefaultTool(null, piDisabled, forReviewer: true, reg));

        // 4. All CLIs disabled -> returns null
        var allDisabled = new JsonObject { ["pi"] = new JsonObject { ["enabled"] = false } };
        foreach (var s in CliCatalog.All)
        {
            allDisabled[s.Id] = new JsonObject { ["enabled"] = false };
        }

        Assert.Null(CliRegistry.ResolveDefaultTool(null, allDisabled, forReviewer: false, reg));
    }

    [Fact]
    public void MigrateDefaultTools_runs_once_for_upgraded_setup_and_skips_fresh_install()
    {
        // Fresh install: tools_setup is absent -> does not migrate
        GlobalSettings.MigrateDefaultTools(_home, CliRegistry.Empty);
        var fresh = GlobalSettings.ReadConfig(_home);
        Assert.Null(fresh[GlobalSettings.DefaultToolsMigratedKey]);

        // Upgrading user: tools_setup == true, no default_tools_migrated
        AiflowJson.Write(GlobalSettings.ConfigPath(_home), new JsonObject
        {
            [GlobalSettings.ToolsSetupKey] = true,
            ["planner_tool"] = new JsonObject { ["complex"] = "codex" },
            ["reviewer_tool"] = "opencode",
        });

        GlobalSettings.MigrateDefaultTools(_home, CliRegistry.Empty);
        var migrated = GlobalSettings.ReadConfig(_home);
        Assert.True(JsonRead.Truthy(migrated[GlobalSettings.DefaultToolsMigratedKey]));
        Assert.Equal("codex", JsonRead.AsString(migrated[GlobalSettings.DefaultTool]));
        Assert.Equal("opencode", JsonRead.AsString(migrated[GlobalSettings.DefaultReviewerTool]));
    }

    [Fact]
    public void Dynamic_subscriptions_and_approvals_include_enabled_plugin_limits()
    {
        CliRegistry.Current = new CliRegistry([MakePi()]);

        Assert.NotNull(Subscriptions.Find("pi"));
        Assert.Equal("Pi Cloud", Subscriptions.Name("pi"));
        Assert.Equal("pi", Subscriptions.Of("pi", "pi/fast", goKey: false));

        Assert.Null(GlobalSettings.SetApproval("pi", "day", JsonValue.Create(75), _home));
        var approvals = GlobalSettings.ReadApproval(_home);
        Assert.Equal(75, JsonRead.Int((approvals["pi"] as JsonObject)?["day"]));
    }

    [Fact]
    public void AgentAccess_and_CoAuthor_resolve_from_CliRegistry()
    {
        CliRegistry.Current = new CliRegistry([MakePi()]);
        Assert.Null(AgentAccess.Refusal("pi", AgentAccess.Read));
        Assert.Null(AgentAccess.Refusal("pi", AgentAccess.Write));
        Assert.Equal("Pi (pi/fast) <pi@example.com>", CoAuthor.Format("pi", "pi/fast"));
    }
}
