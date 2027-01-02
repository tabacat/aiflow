using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Service.Tests;

public sealed class PluginSettingsConfigActionsTests : PanelCase
{
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;

    public override void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        base.Dispose();
    }

    private static CliRegistry RegistryWithPluginSettings() => new(
    [
        new CliDescriptor(
            "cli-claude",
            "1.0.1",
            string.Empty,
            null,
            Enabled: true,
            "claude",
            new CliText("Claude Code", "Claude Code"),
            "CC",
            DefaultOn: true,
            null,
            null,
            new CliCapabilities(true, true, "holder", true, true, true, true, 500_000, ["read", "write"], ["low", "medium", "high"], ["opus", "sonnet", "haiku"], "alias", FixedWindow: false),
            null,
            null,
            null,
            null,
            [],
            null,
            [
                new CliSettingDescriptor(
                    "cache_ttl",
                    "choice",
                    ["planner", "worker", "reviewer"],
                    new CliText("Срок кэша", "Cache lifetime"),
                    null,
                    JsonValue.Create(string.Empty),
                    [
                        new CliSettingChoice(string.Empty, new CliText("Авто", "Auto")),
                        new CliSettingChoice("5m", new CliText("5м", "5m")),
                        new CliSettingChoice("1h", new CliText("1ч", "1h")),
                    ],
                    LegacyKeys: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["planner"] = "planner_cache_ttl",
                        ["worker"] = "worker_cache_ttl",
                        ["reviewer"] = "reviewer_cache_ttl",
                    }),
                new CliSettingDescriptor(
                    "retries",
                    "number",
                    ["worker"],
                    new CliText("Повторы", "Retries"),
                    null,
                    JsonValue.Create(2),
                    [],
                    Min: 1,
                    Max: 5),
            ]),
    ]);

    [Fact]
    public void Project_mode_saves_and_resets_legacy_and_namespaced_plugin_settings()
    {
        CliRegistry.Current = RegistryWithPluginSettings();

        var (status, body) = Run("set_project_config", new JsonObject
        {
            ["set"] = new JsonObject
            {
                ["planner_cache_ttl"] = "1h",
                ["cli_claude.worker_retries"] = 4,
            },
            ["reset"] = new JsonArray(),
        });

        Assert.Equal(200, status);
        var opts = body["options"]!.AsArray().ToDictionary(o => (string)o!["key"]!);
        Assert.Equal("1h", (string)opts["planner_cache_ttl"]!["value"]!);
        Assert.Equal(4, (int)opts["cli_claude.worker_retries"]!["value"]!);

        var (badStatus, badBody) = Run("set_project_config", new JsonObject
        {
            ["set"] = new JsonObject { ["cli_claude.worker_retries"] = 99 },
            ["reset"] = new JsonArray(),
        });
        Assert.Equal(400, badStatus);
        Assert.NotNull(badBody["fields"]!["cli_claude.worker_retries"]);

        var (resetStatus, resetBody) = Run("set_project_config", new JsonObject
        {
            ["set"] = new JsonObject(),
            ["reset"] = new JsonArray("planner_cache_ttl", "cli_claude.worker_retries"),
        });
        Assert.Equal(200, resetStatus);
        var resetOpts = resetBody["options"]!.AsArray().ToDictionary(o => (string)o!["key"]!);
        Assert.Equal(string.Empty, (string)resetOpts["planner_cache_ttl"]!["value"]!);
        Assert.Equal(2, (int)resetOpts["cli_claude.worker_retries"]!["value"]!);
    }

    [Fact]
    public void Defaults_mode_saves_and_resets_plugin_settings()
    {
        CliRegistry.Current = RegistryWithPluginSettings();

        var (status, body) = Run("set_default_config", new JsonObject
        {
            ["set"] = new JsonObject
            {
                ["worker_cache_ttl"] = "5m",
                ["cli_claude.worker_retries"] = 3,
            },
            ["reset"] = new JsonArray(),
        });

        Assert.Equal(200, status);
        var opts = body["options"]!.AsArray().ToDictionary(o => (string)o!["key"]!);
        Assert.Equal("5m", (string)opts["worker_cache_ttl"]!["value"]!);
        Assert.True((bool)opts["worker_cache_ttl"]!["is_set"]!);
        Assert.Equal(3, (int)opts["cli_claude.worker_retries"]!["value"]!);
        Assert.True((bool)opts["cli_claude.worker_retries"]!["is_set"]!);
    }
}
