using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Service;
using Aiflow.Service.Harness;
using Aiflow.Service.Limits;

namespace Aiflow.Service.Tests;

[Collection(ServiceCollection.Name)]
public sealed class CliPluginPart4ServiceTests : IDisposable
{
    private readonly CliRegistry _savedRegistry = CliRegistry.Current;
    private readonly ICliPluginBridge? _savedBridge = CliBridge.Current;

    public void Dispose()
    {
        CliRegistry.Current = _savedRegistry;
        CliBridge.Current = _savedBridge;
    }

    [Fact]
    public void PluginHarness_ForwardsAiflowArgvAndPreservesChangedAndManual()
    {
        JsonObject? captured = null;
        var bridge = new StubBridge((pluginId, method, payload) =>
        {
            captured = payload;
            return new JsonObject
            {
                ["ok"] = true,
                ["changed"] = false,
                ["message"] = "already installed",
                ["manual"] = new JsonArray("claude plugin update takt@local"),
            };
        });

        var harnessDesc = new CliHarnessDescriptor("claude-code", new CliText("Claude Code", "Claude Code"), new CliText("", ""), null, null, false, true, true, null);
        var cliDesc = new CliDescriptor("cli-claude", "1.0.0", "/p", "CliClaude.dll", true, "claude",
            new CliText("Claude Code", "Claude Code"), "CC", true, null, null,
            new CliCapabilities(true, true, "holder", true, true, true, true, 500_000, ["read", "write"], [], [], "alias"),
            null, null, null, null, [harnessDesc], null);

        var harness = new PluginHarness(cliDesc, harnessDesc, new HarnessEnv(), bridge);
        var step = harness.InstallMcp();

        Assert.True(step.Ok);
        Assert.False(step.Changed);
        Assert.Single(step.Manual, "claude plugin update takt@local");
        Assert.NotNull(captured);
        Assert.Equal("claude-code", captured["target"]?.GetValue<string>());
    }

    [Fact]
    public void LimitsMonitor_HashesTwoPartAccountAndUserIdByteForByteWithLegacy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "takt-lim-p4-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var bridge = new StubBridge((_, method, _) =>
            {
                if (method == "cli.limits")
                {
                    return new JsonObject
                    {
                        ["provider"] = "codex",
                        ["state"] = "ok",
                        ["plan"] = "Pro",
                        ["account_id"] = "acct-1",
                        ["user_id"] = "user-2",
                        ["source"] = "codex_app_server",
                        ["windows"] = new JsonArray(new JsonObject { ["key"] = "five_hour", ["used_percent"] = 20 }),
                        ["complete"] = true,
                    };
                }

                return null;
            });

            var codexDesc = new CliDescriptor("cli-codex", "1.0.0", "/p", "CliCodex.dll", true, "codex",
                new CliText("Codex", "Codex"), "Cx", false, null, null,
                new CliCapabilities(true, true, "oneshot", true, true, true, false, 500_000, ["write"], [], [], null),
                null, null, null, null, [],
                new CliLimitsDescriptor("codex", new CliText("Codex", "Codex"), null, ["five_hour", "week"]));

            CliRegistry.Current = new CliRegistry([codexDesc]);
            CliBridge.Current = bridge;

            var monitor = new LimitsMonitor(new ServiceSeams(), dir, () => [], _ => { }, () => null, run: a => a());
            var limits = monitor.Refresh();
            var providers = limits["providers"] as JsonArray;
            Assert.NotNull(providers);
            var codex = providers.OfType<JsonObject>().FirstOrDefault(p => p["id"]?.GetValue<string>() == "codex");
            Assert.NotNull(codex);
            Assert.Equal("codex_app_server", codex["source"]?.GetValue<string>());
            Assert.Equal(SubscriptionAccount.Of("codex", "acct-1", "user-2"), codex["account"]?.GetValue<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LimitsMonitor_RetriesImmediatelyWhenPluginNotReadyAtStartupAndPreservesWindowsOnUnauthorized()
    {
        var dir = Path.Combine(Path.GetTempPath(), "takt-lim-oc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var calls = 0;
            var bridge = new StubBridge((_, method, _) =>
            {
                if (method != "cli.limits")
                {
                    return null;
                }

                calls++;
                if (calls == 1)
                {
                    return null; // plugin runner still starting
                }

                if (calls == 2)
                {
                    return new JsonObject
                    {
                        ["provider"] = "opencode",
                        ["state"] = "ok",
                        ["plan"] = "Go",
                        ["account_id"] = "go-key",
                        ["source"] = "opencode_api",
                        ["fetched_at"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        ["windows"] = new JsonArray(new JsonObject
                        {
                            ["key"] = "five_hour",
                            ["used_percent"] = 30,
                            ["resets_at"] = DateTimeOffset.UtcNow.AddHours(3).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        }),
                        ["complete"] = true,
                    };
                }

                return new JsonObject
                {
                    ["provider"] = "opencode",
                    ["state"] = "unauthorized",
                    ["plan"] = "Go",
                    ["account_id"] = "go-key",
                    ["source"] = "opencode_api",
                    ["windows"] = new JsonArray(),
                };
            });

            var opencodeDesc = new CliDescriptor("cli-opencode", "1.0.3", "/p", "CliOpencode.dll", true, "opencode",
                new CliText("opencode", "opencode"), "oc", true, null, null,
                new CliCapabilities(true, true, "holder", true, true, true, false, 200_000, ["read", "write"], [], [], "provider/model"),
                null, null, null, null, [],
                new CliLimitsDescriptor("opencode", new CliText("opencode", "opencode"), null, ["five_hour", "week", "month"], ["opencode-go/"], RequiresKeyFile: "opencode-go.key"));

            CliRegistry.Current = new CliRegistry([opencodeDesc]);
            CliBridge.Current = bridge;

            var monitor = new LimitsMonitor(new ServiceSeams(), dir, () => [], _ => { }, () => null, run: a => a());

            // First tick: plugin not ready yet -> must not throttle for 5 minutes
            monitor.Tick();
            Assert.Equal(1, calls);
            Assert.Empty((monitor.Limits()?["providers"] as JsonArray)!);

            // Second tick immediately afterward: retries and populates opencode limits
            monitor.Tick();
            Assert.Equal(2, calls);
            var okProviders = monitor.Limits()?["providers"] as JsonArray;
            var oc = okProviders?.OfType<JsonObject>().FirstOrDefault(p => p["id"]?.GetValue<string>() == "opencode");
            Assert.NotNull(oc);
            Assert.Equal("ok", oc["status"]?.GetValue<string>());
            var ocWin = (oc["windows"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(w => w["id"]?.GetValue<string>() == "five_hour");
            Assert.NotNull(ocWin);
            Assert.Equal("ok", ocWin["state"]?.GetValue<string>());
            Assert.Equal(30, ocWin["used_percent"]?.GetValue<double>());
            Assert.NotNull(ocWin["resets_at"]?.GetValue<string>());

            // Unauthorized error preserves prior windows and reports status "error"
            var refreshed = monitor.Refresh();
            var errOc = (refreshed["providers"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(p => p["id"]?.GetValue<string>() == "opencode");
            Assert.NotNull(errOc);
            Assert.Equal("error", errOc["status"]?.GetValue<string>());
            Assert.Equal("unauthorized", errOc["reason"]?.GetValue<string>());
            var errWin = (errOc["windows"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(w => w["id"]?.GetValue<string>() == "five_hour");
            Assert.NotNull(errWin);
            Assert.Equal(30, errWin["used_percent"]?.GetValue<double>());
            Assert.NotNull(errWin["resets_at"]?.GetValue<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class StubBridge(Func<string, string, JsonObject?, JsonObject?> handler) : ICliPluginBridge
    {
        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default) =>
            Task.FromResult(handler(pluginId, method, payload));
    }
}
