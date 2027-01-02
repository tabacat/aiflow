using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;

namespace Aiflow.Core.Tests;

[Collection(LanguageCollection.Name)]
public sealed class CliRegistrySettingsTests : IDisposable
{
    private readonly TempEnv _env = new();
    private readonly TempProject _p = new();
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        _p.Dispose();
        _env.Dispose();
    }

    [Fact]
    public void Load_ParsesCliSettingsAndStoreDefaultsRetainPluginKeys()
    {
        var pluginDir = Path.Combine(AiflowPaths.Home(), "app-plugins", "cli-demo", "versions", "1.0.0");
        Directory.CreateDirectory(pluginDir);
        AiflowJson.Write(Path.Combine(AiflowPaths.Home(), "app-plugins", "plugins.json"), new JsonObject
        {
            ["plugins"] = new JsonObject
            {
                ["cli-demo"] = new JsonObject
                {
                    ["folder"] = "1.0.0",
                    ["version"] = "1.0.0",
                    ["enabled"] = true,
                    ["rights"] = new JsonArray("cli"),
                },
            },
        });
        AiflowJson.Write(Path.Combine(pluginDir, "plugin.json"), JsonNode.Parse("""
            {
              "id": "cli-demo",
              "version": "1.0.0",
              "api": "1.9",
              "rights": ["cli"],
              "cli": {
                "id": "demo",
                "name": "Demo",
                "abbr": "DM",
                "capabilities": { "session": true },
                "settings": [
                  {
                    "key": "cache_ttl",
                    "kind": "choice",
                    "roles": ["planner"],
                    "label": { "en": "Cache", "ru": "Кэш" },
                    "default": "",
                    "choices": [
                      { "value": "", "label": { "en": "Auto", "ru": "Авто" } },
                      { "value": "5m", "label": { "en": "5m", "ru": "5м" } }
                    ],
                    "legacy_keys": { "planner": "planner_cache_ttl" }
                  },
                  {
                    "key": "retries",
                    "kind": "number",
                    "roles": ["worker"],
                    "label": { "en": "Retries", "ru": "Повторы" },
                    "min": 1,
                    "max": 5,
                    "default": 2
                  }
                ]
              }
            }
            """)!);

        var reg = CliRegistry.Load(AiflowPaths.Home());
        var desc = reg.Find("demo");
        Assert.NotNull(desc);
        Assert.NotNull(desc.Settings);
        Assert.Equal(2, desc.Settings.Count);
        Assert.Equal("planner_cache_ttl", desc.Settings[0].ConfigKey("demo", "planner"));
        Assert.Equal("cli_demo.worker_retries", desc.Settings[1].ConfigKey("demo", "worker"));

        CliRegistry.Current = reg;

        // ServiceDefaults keeps both legacy and non-legacy declared plugin keys, ignoring unknown machine keys
        AiflowJson.Write(Path.Combine(AiflowPaths.Home(), "config.json"), new JsonObject
        {
            ["lang"] = "en",
            ["planner_cache_ttl"] = "5m",
            ["cli_demo"] = new JsonObject { ["worker_retries"] = 4 },
        });

        var serviceDefaults = Store.ServiceDefaults(AiflowPaths.Home());
        Assert.False(serviceDefaults.ContainsKey("lang"));
        Assert.Equal("5m", (string)serviceDefaults["planner_cache_ttl"]!);
        Assert.Equal(4, (int)serviceDefaults["cli_demo"]!["worker_retries"]!);

        var defaults = Store.Defaults(AiflowPaths.Home());
        Assert.Equal("5m", (string)defaults["planner_cache_ttl"]!);
        Assert.Equal(4, (int)defaults["cli_demo"]!["worker_retries"]!);

        // MigrateConfig backfills missing sub-keys inside cli_demo
        var store = new Store(_p.Root, home: AiflowPaths.Home());
        store.SetConfig("cli_demo", new JsonObject { ["other"] = 1 });
        var added = store.MigrateConfig();
        Assert.Contains("cli_demo.worker_retries", added);
        Assert.Equal(4, (int)store.Config()["cli_demo"]!["worker_retries"]!);
    }

    [Fact]
    public void Load_ParsesLimitsPollSettingAndExposesItOnSubscriptions()
    {
        var pluginDir = Path.Combine(AiflowPaths.Home(), "app-plugins", "cli-poll", "versions", "1.0.0");
        Directory.CreateDirectory(pluginDir);
        AiflowJson.Write(Path.Combine(AiflowPaths.Home(), "app-plugins", "plugins.json"), new JsonObject
        {
            ["plugins"] = new JsonObject
            {
                ["cli-poll"] = new JsonObject
                {
                    ["folder"] = "1.0.0",
                    ["version"] = "1.0.0",
                    ["enabled"] = true,
                    ["rights"] = new JsonArray("cli"),
                },
            },
        });
        AiflowJson.Write(Path.Combine(pluginDir, "plugin.json"), JsonNode.Parse("""
            {
              "id": "cli-poll",
              "name": "Poll CLI",
              "version": "1.0.0",
              "api": "1.9",
              "rights": ["cli"],
              "cli": {
                "id": "pollcli",
                "name": "Poll CLI",
                "abbr": "PL",
                "default_on": true,
                "capabilities": { "session": true, "reviews": false, "review_mode": "none" },
                "limits": {
                  "provider": "pollcli",
                  "name": "Poll",
                  "windows": ["five_hour"],
                  "poll_setting": {
                    "key": "claude_usage_poll",
                    "label": { "ru": "Точные данные", "en": "Exact data" },
                    "text": { "ru": "опрашивать раз в 5 минут", "en": "poll every 5 minutes" }
                  }
                }
              }
            }
            """)!);

        var reg = CliRegistry.Load(AiflowPaths.Home());
        var desc = reg.Find("pollcli");
        Assert.NotNull(desc?.Limits?.PollSetting);
        Assert.Equal("claude_usage_poll", desc.Limits.PollSetting.Key);
        Assert.Equal("Точные данные", desc.Limits.PollSetting.LabelText.Ru);
        Assert.Equal("Exact data", desc.Limits.PollSetting.LabelText.En);

        var sub = Assert.Single(Subscriptions.AllProviders(reg), s => s.Id == "pollcli");
        Assert.NotNull(sub.PollSetting);
        Assert.Equal("claude_usage_poll", sub.PollSetting.Key);
        Assert.Equal("poll every 5 minutes", sub.PollSetting.TextContent.En);
    }
}
