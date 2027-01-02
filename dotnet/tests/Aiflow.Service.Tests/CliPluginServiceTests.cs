using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.PluginHost;
using Aiflow.Server.Modes;
using Aiflow.Service.Actions;
using Aiflow.Service.CliTools;
using Aiflow.Service.Harness;
using Aiflow.Service.Limits;
using Aiflow.Service.Plugins;
using Aiflow.Tools.Sessions;
using Xunit;

namespace Aiflow.Service.Tests;

[Collection(ServiceCollection.Name)]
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
        Aiflow.Testing.TempDirs.Delete(_home);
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
    public void CliDetector_caches_plugin_detect_within_ttl_and_emits_uniform_metadata_and_builtin_session_hints()
    {
        var desc = MakePi(pluginInstall: true, pluginUpdate: true);
        CliRegistry.Current = new CliRegistry([desc, Aiflow.Testing.TestCliPlugins.CodexDescriptor()]);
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

        // Built-in rows preserve localized session_hint
        var codexRow = detector.Row("codex", models: false)!;
        Assert.False(string.IsNullOrEmpty(JsonRead.AsString(codexRow["session_hint"])));
    }

    [Fact]
    public void PluginStore_CatalogSeeded_ActivePluginFolders_and_PruneOrphanedVersions_work()
    {
        var store = new PluginStore(_home);
        Assert.False(store.Read().CatalogSeeded);

        var plugins = new AppPlugins(new ServiceSeams(), _home, () => { }, _ => { });
        plugins.EnsureOfficialCatalog();
        Assert.True(new PluginStore(_home).Read().CatalogSeeded);
        Assert.Contains(AppPlugins.OfficialCatalog, new PluginStore(_home).Read().Sources);

        // Removing the official catalog keeps CatalogSeeded = true so EnsureOfficialCatalog does not re-add it
        new PluginStore(_home).Change(f => f with { Sources = [] });
        plugins.EnsureOfficialCatalog();
        Assert.True(new PluginStore(_home).Read().CatalogSeeded);
        Assert.Empty(new PluginStore(_home).Read().Sources);

        // ActivePluginFolders shields non-stopped hosted sessions; PruneOrphanedVersions deletes only after session stops
        var verDir = Path.Combine(_home, "app-plugins", "cli-pi", "versions", "1.0.0-abc");
        Directory.CreateDirectory(verDir);
        File.WriteAllText(Path.Combine(verDir, "marker.txt"), "keep");
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = "pi-11111111",
            ["tool"] = "pi",
            ["status"] = HostedSessions.Running,
            ["launch"] = new JsonObject { ["plugin_folder"] = verDir },
        }, _home);

        plugins.PruneOrphanedVersions();
        Assert.True(Directory.Exists(verDir));

        HostedSessions.Write(new JsonObject
        {
            ["sid"] = "pi-11111111",
            ["tool"] = "pi",
            ["status"] = HostedSessions.Stopped,
            ["launch"] = new JsonObject { ["plugin_folder"] = verDir },
        }, _home);

        plugins.PruneOrphanedVersions();
        Assert.False(Directory.Exists(verDir));
    }

    [Fact]
    public async Task ServiceCliBridge_returns_null_when_plugin_not_running()
    {
        var store = new PluginStore(_home);
        var plugins = new AppPlugins(new ServiceSeams(), _home, () => { }, _ => { });
        var bridge = new ServiceCliBridge(plugins);
        Assert.Null(await bridge.CallAsync("cli-pi", "cli.detect"));
    }

    [Fact]
    public void LimitStates_computes_day_and_custom_duration_windows_and_localized_source_labels()
    {
        CliRegistry.Current = new CliRegistry([MakePi()]);
        var now = DateTimeOffset.UtcNow;
        var data = new ProviderData("pi", "Pi Cloud", "Pro", "plugin:cli-pi", "ok", null, now,
            [
                new LimitWindowData("day", 42, now.AddHours(12)),
                new LimitWindowData("custom", 10, now.AddMinutes(60), DurationMinutes: 120),
            ],
            SourceLabel: "Pi Source");
        var rendered = LimitStates.Provider(data, now, 90);
        Assert.Equal("Pi Source", JsonRead.AsString(rendered["source_label"]));
        Assert.Equal(86_400, (long)LimitStates.Length("day", now.AddHours(12)).TotalSeconds);
        Assert.Equal(7_200, (long)LimitStates.Length("custom", now.AddMinutes(60), 120).TotalSeconds);

        // Built-in source labels are localized
        var builtin = LimitStates.Provider(new ProviderData("codex", "Codex", "Plus", "codex_app_server", "ok", null, now, []), now, 90);
        Assert.NotEqual("Codex", JsonRead.AsString(builtin["source_label"]));

        var settings = MachineSettingsActions.MachineSettings(new JsonObject());
        var providers = (settings["limits_providers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var piProvider = Assert.Single(providers, p => JsonRead.AsString(p["id"]) == "pi");
        Assert.False(piProvider.ContainsKey("poll_setting"));

        var withPoll = MakePi() with
        {
            Limits = MakePi().Limits! with
            {
                PollSetting = new CliLimitsPollSetting(
                    "claude_usage_poll",
                    new CliText("Точные данные", "Exact data"),
                    new CliText("раз в 5 минут", "every 5 minutes")),
            },
        };
        CliRegistry.Current = new CliRegistry([withPoll]);
        var settingsWithPoll = MachineSettingsActions.MachineSettings(new JsonObject());
        var pollProvider = Assert.Single(
            (settingsWithPoll["limits_providers"] as JsonArray ?? []).OfType<JsonObject>(),
            p => JsonRead.AsString(p["id"]) == "pi");
        var pollObj = Assert.IsType<JsonObject>(pollProvider["poll_setting"]);
        Assert.Equal("claude_usage_poll", JsonRead.AsString(pollObj["key"]));
        Assert.Equal(Lang.L("Точные данные", "Exact data"), JsonRead.AsString(pollObj["label"]));
        Assert.Equal(Lang.L("раз в 5 минут", "every 5 minutes"), JsonRead.AsString(pollObj["text"]));
    }

    [Fact]
    public void LimitsMonitor_polls_plugin_limits_and_allows_dynamic_provider_windows()
    {
        CliRegistry.Current = new CliRegistry([MakePi()]);
        var resetAt = Time.Iso(DateTimeOffset.UtcNow.AddHours(6));
        CliBridge.Current = new CountingBridge((pluginId, method, _) =>
        {
            if (pluginId == "cli-pi" && method == "cli.limits")
            {
                return new JsonObject
                {
                    ["state"] = "ok",
                    ["plan"] = "Pro",
                    ["windows"] = new JsonArray(new JsonObject
                    {
                        ["key"] = "day",
                        ["used_percent"] = 95,
                        ["resets_at"] = resetAt,
                        ["duration_minutes"] = 1440,
                    }),
                };
            }

            return new JsonObject();
        });

        var seams = new ServiceSeams { Which = _ => null };
        var monitor = new LimitsMonitor(seams, _home, () => [], _ => { }, () => null, run: a => a());
        monitor.Tick();

        var snap = monitor.Limits()!;
        var providers = (snap["providers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var pi = providers.Single(p => JsonRead.AsString(p["id"]) == "pi");
        Assert.Equal("Pi Cloud", JsonRead.AsString(pi["name"]));
        Assert.Equal(Lang.L("Источник Pi", "Pi Source"), JsonRead.AsString(pi["source_label"]));
        var day = (pi["windows"] as JsonArray ?? []).OfType<JsonObject>().Single(w => JsonRead.AsString(w["id"]) == "day");
        Assert.Equal(95d, JsonRead.Float(day["used_percent"]));

        monitor.Allow("pi", ["day"]);
        var afterAllow = monitor.Limits()!;
        var holds = (afterAllow["holds"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        Assert.DoesNotContain(holds, h => JsonRead.AsString(h["provider"]) == "pi");
    }

    [Fact]
    public void PanelActions_Tools_surfaces_pi_metadata_and_returns_400_on_plugin_login_failure()
    {
        CliRegistry.Current = new CliRegistry([MakePi(pluginInstall: true)]);
        CliBridge.Current = new CountingBridge((_, method, _) => method switch
        {
            "cli.detect" => new JsonObject { ["installed"] = true, ["signed_in"] = false, ["version"] = "1.0.0" },
            "cli.login" => new JsonObject { ["ok"] = false, ["message"] = "Run pi auth login in your terminal" },
            _ => new JsonObject(),
        });

        var seams = new ServiceSeams { Which = _ => null, HarnessEnv = new HarnessEnv { AiflowHome = () => _home } };
        var actions = PanelHost.ActionsOf(new LocalProjects(() => [], TimeProvider.System), null, () => { }, seams);

        var (getStatus, getBody) = actions.Run(new JsonObject { ["action"] = "get_tools" }, LocalActions.Panel);
        Assert.Equal(200, getStatus);
        var tools = (getBody["tools"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        Assert.Contains(tools, t => JsonRead.AsString(t["id"]) == "pi" && JsonRead.AsString(t["plugin_id"]) == "cli-pi");

        var (loginStatus, loginBody) = actions.Run(new JsonObject { ["action"] = "tool_login", ["id"] = "pi" }, LocalActions.Panel);
        Assert.Equal(400, loginStatus);
        Assert.False(JsonRead.Truthy(loginBody["ok"]));
        Assert.Contains("pi auth login", JsonRead.AsString(loginBody["error"]));
    }

    [Fact]
    public void PanelActions_Tools_Used_emits_upgrade_prompt_for_missing_configured_cli_and_installable_plugins()
    {
        CliRegistry.Current = new CliRegistry([]);
        var projDir = Path.Combine(_home, "proj");
        Directory.CreateDirectory(Path.Combine(projDir, ".aiflow"));
        File.WriteAllText(Path.Combine(projDir, ".aiflow", "config.json"), """{"worker_tool":"pi"}""");

        var seams = new ServiceSeams { Which = _ => null, HarnessEnv = new HarnessEnv { AiflowHome = () => _home } };
        var actions = PanelHost.ActionsOf(new LocalProjects(() => [projDir], TimeProvider.System), null, () => { }, seams);

        var (status, body) = actions.Run(new JsonObject { ["action"] = "get_tools" }, LocalActions.Panel);
        Assert.Equal(200, status);
        var tools = (body["tools"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var missingPi = tools.Single(t => JsonRead.AsString(t["id"]) == "pi");
        Assert.True(JsonRead.Truthy(missingPi["upgrade_prompt"]));
        Assert.Equal(CliStates.Missing, JsonRead.AsString(missingPi["state"]));
        Assert.NotEmpty((missingPi["used_by"] as JsonArray ?? []).OfType<JsonObject>());
        Assert.IsType<JsonArray>(body["installable_plugins"]);
    }

    [Fact]
    public void ServiceHost_Channel_handles_cli_call_and_Round_prunes_orphaned_versions()
    {
        var prevHome = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        Environment.SetEnvironmentVariable("AIFLOW_HOME", _home);
        try
        {
            var seams = new ServiceSeams { Which = _ => null, HarnessEnv = new HarnessEnv { AiflowHome = () => _home } };
            var host = new ServiceHost(seams);

            var badReq = host.Answer(new JsonObject { ["cmd"] = "cli_call" });
            Assert.False(JsonRead.Truthy(badReq["ok"]));
            Assert.Contains("plugin_id", JsonRead.AsString(badReq["error"]));

            var notRunning = host.Answer(new JsonObject { ["cmd"] = "cli_call", ["plugin_id"] = "cli-pi", ["method"] = "cli.detect" });
            Assert.False(JsonRead.Truthy(notRunning["ok"]));
            Assert.Contains("cli-pi", JsonRead.AsString(notRunning["error"]));

            // Remove retains version folder while a hosted session is active; ServiceHost.Round prunes after it stops
            var verDir = Path.Combine(_home, "app-plugins", "cli-pi", "versions", "1.0.0-abc");
            Directory.CreateDirectory(verDir);
            File.WriteAllText(Path.Combine(verDir, "plugin.json"), """{"id":"cli-pi","version":"1.0.0","api":1,"entry":"CliPi.dll","name":"Pi"}""");

            new PluginStore(_home).Change(f => f with
            {
                Plugins = [new InstalledPlugin("cli-pi", new PluginText("Pi", "Pi"), new PluginText("Pi", "Pi"), "1.0.0", new PluginApi(1, 6), "CliPi.dll", "1.0.0-abc", "local", "abc", true, ["cli"])],
            });

            HostedSessions.Write(new JsonObject
            {
                ["sid"] = "pi-22222222",
                ["tool"] = "pi",
                ["status"] = HostedSessions.Running,
                ["launch"] = new JsonObject { ["plugin_folder"] = verDir },
            }, _home);

            host.Plugins.Remove("cli-pi", data: false);
            Assert.True(Directory.Exists(verDir));

            HostedSessions.Write(new JsonObject
            {
                ["sid"] = "pi-22222222",
                ["tool"] = "pi",
                ["status"] = HostedSessions.Stopped,
                ["launch"] = new JsonObject { ["plugin_folder"] = verDir },
            }, _home);

            host.Round(Time.Iso());
            Assert.False(Directory.Exists(verDir));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AIFLOW_HOME", prevHome);
        }
    }
}
