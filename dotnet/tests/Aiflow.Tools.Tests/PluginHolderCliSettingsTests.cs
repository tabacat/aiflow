using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Holder;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

public sealed class PluginHolderCliSettingsTests : IDisposable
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

    private sealed class CapturingBridge : ICliPluginBridge
    {
        public List<(string PluginId, string Method, JsonObject Payload)> Calls { get; } = [];

        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((pluginId, method, payload?.DeepClone().AsObject() ?? []));
            if (method == "cli.check_launch")
            {
                return Task.FromResult<JsonObject?>(new JsonObject { ["ok"] = true });
            }

            return Task.FromResult<JsonObject?>(new JsonObject
            {
                ["harness"] = "adapter",
                ["adapter_argv"] = new JsonArray("holder", "adapter.mjs"),
                ["adapter_config"] = new JsonObject(),
            });
        }
    }

    private static CliDescriptor MakeDescriptor() => new(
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
        new CliCapabilities(true, true, "holder", true, true, true, true, 500_000, ["read", "write"], ["low", "high"], ["opus"], "alias", FixedWindow: false),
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
                ["worker", "reviewer"],
                new CliText("Повторы", "Retries"),
                null,
                JsonValue.Create(2),
                [],
                Min: 1,
                Max: 5),
        ]);

    [Fact]
    public void Session_and_review_payloads_forward_Extra_from_declared_plugin_settings()
    {
        var desc = MakeDescriptor();
        CliRegistry.Current = new CliRegistry([desc]);

        _p.Store.UpdateConfig(new Dictionary<string, JsonNode?>
        {
            ["worker_cache_ttl"] = "1h",
            ["reviewer_cache_ttl"] = "5m",
            ["cli_claude.worker_retries"] = 4,
            ["cli_claude.reviewer_retries"] = 3,
        }, []);

        var bridge = new CapturingBridge();
        var seams = new HostedSeams
        {
            Home = AiflowPaths.Home(),
            Aiflow = () => ["takt"],
            Holder = _ => ("takt-holder", null),
            Spawn = (_, _, _) => 4242,
            Channel = (_, _) => new JsonObject { ["ok"] = true },
        };
        var cli = new PluginHolderCli(_p.Root, desc, seams, bridge);

        cli.Launch(new LaunchSpec
        {
            Agent = "takt:worker",
            Name = "worker: t1",
            Prompt = "do work",
            CacheSetting = "worker_cache_ttl",
            SettingsRole = "worker",
        });

        var sessionCall = bridge.Calls.Single(c => c.Method == "cli.prepare_session").Payload;
        Assert.Equal("1h", (string)sessionCall["cache_ttl"]!);
        Assert.Equal("1h", (string)sessionCall["extra"]!["cache_ttl"]!);
        Assert.Equal(4, (int)sessionCall["extra"]!["retries"]!);

        cli.ReviewerLaunch(new ReviewerSpec(
            "rev-1",
            _p.Root,
            "review",
            [],
            "opus",
            "high",
            new Dictionary<string, string>(),
            "takt:reviewer"));

        var reviewCall = bridge.Calls.Single(c => c.Method == "cli.prepare_review").Payload;
        Assert.Equal("5m", (string)reviewCall["cache_ttl"]!);
        Assert.Equal("5m", (string)reviewCall["extra"]!["cache_ttl"]!);
        Assert.Equal(3, (int)reviewCall["extra"]!["retries"]!);
    }

    [Fact]
    public void Empty_settings_role_does_not_apply_worker_or_planner_settings()
    {
        var desc = MakeDescriptor();
        CliRegistry.Current = new CliRegistry([desc]);

        _p.Store.UpdateConfig(new Dictionary<string, JsonNode?> { ["worker_cache_ttl"] = "1h" }, []);

        var bridge = new CapturingBridge();
        var seams = new HostedSeams
        {
            Home = AiflowPaths.Home(),
            Aiflow = () => ["takt"],
            Holder = _ => ("takt-holder", null),
            Spawn = (_, _, _) => 4242,
            Channel = (_, _) => new JsonObject { ["ok"] = true },
        };
        var cli = new PluginHolderCli(_p.Root, desc, seams, bridge);

        cli.Launch(new LaunchSpec
        {
            Agent = "takt:session",
            Name = "worker: interactive",
            Prompt = "hi",
            CacheSetting = string.Empty,
            SettingsRole = string.Empty,
        });

        var sessionCall = bridge.Calls.Single(c => c.Method == "cli.prepare_session").Payload;
        Assert.Null(sessionCall["cache_ttl"]);
        Assert.Null(sessionCall["extra"]);
    }
}
