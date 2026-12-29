using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Service.Harness;
using Aiflow.Service.Limits;
using Aiflow.Testing;

namespace Aiflow.Service.Tests;

[Collection(ServiceCollection.Name)]
public sealed class CliPluginPart3ServiceTests : IDisposable
{
    private readonly TempEnv _env = new();
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;
    private readonly ICliPluginBridge? _prevBridge = CliBridge.Current;

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        CliBridge.Current = _prevBridge;
        _env.Dispose();
    }

    [Fact]
    public void PluginStageStageSharedWritesAiflowMdSkillsAndVersionStamp()
    {
        var dir = PluginStage.StageShared(_env.AiflowHome, "2.5.9");

        Assert.Equal(PluginStage.SharedRoot(_env.AiflowHome, "2.5.9"), dir);
        Assert.True(File.Exists(Path.Combine(dir, "AIFLOW.md")));
        Assert.True(Directory.Exists(Path.Combine(dir, "skills")));
        Assert.Equal("2.5.9", PluginStage.Version(dir));
    }

    [Fact]
    public void LimitsMonitorHandlesMultiProviderPluginLimitsRefreshNoteAndHoldDrops()
    {
        var desc = new CliDescriptor(
            "cli-antigravity",
            "1.0.0",
            _env.Dir,
            "CliAntigravity.dll",
            Enabled: true,
            CliId: "antigravity",
            NameText: new CliText("Antigravity CLI", "Antigravity CLI"),
            Abbr: "Ag",
            DefaultOn: false,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(true, false, "none", true, false, false, false, 500_000, ["write"], [], [], null),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: new CliLimitsDescriptor(
                "antigravity",
                new CliText("Antigravity (Gemini)", "Antigravity (Gemini)"),
                new CliText("источник agy", "source agy"),
                ["five_hour", "week"],
                ExtraProviders:
                [
                    new CliExtraLimitsDescriptor(
                        "antigravity_3p",
                        new CliText("Antigravity (Claude/GPT)", "Antigravity (Claude/GPT)"),
                        ["five_hour", "week"],
                        ["claude", "gpt"]),
                ]));
        CliRegistry.Current = new CliRegistry([desc]);

        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var resetIso = Time.Iso(now.AddHours(3));
        var response = new JsonObject
        {
            ["provider"] = "antigravity",
            ["state"] = "ok",
            ["account_id"] = "alice@example.com",
            ["complete"] = true,
            ["windows"] = new JsonArray(
                new JsonObject { ["key"] = "five_hour", ["used_percent"] = 85.0, ["resets_at"] = resetIso },
                new JsonObject { ["key"] = "week", ["used_percent"] = 0.0, ["not_started"] = true }),
            ["additional_providers"] = new JsonArray(new JsonObject
            {
                ["provider"] = "antigravity_3p",
                ["state"] = "ok",
                ["account_id"] = "alice@example.com",
                ["complete"] = true,
                ["windows"] = new JsonArray(new JsonObject { ["key"] = "five_hour", ["used_percent"] = 90.0, ["resets_at"] = resetIso }),
            }),
        };

        var bridge = new StubCliBridge((_, method, _) => method == "cli.limits" ? response.DeepClone().AsObject() : null);
        CliBridge.Current = bridge;
        GlobalSettings.SetApproval("antigravity_3p", "five_hour", 80, _env.AiflowHome);

        var seams = new ServiceSeams { Clock = new FixedTime(now) };
        var monitor = new LimitsMonitor(seams, _env.AiflowHome, () => [], _ => { }, () => null, run: work => work());

        var refreshed = monitor.Refresh();
        var providers = refreshed["providers"]!.AsArray().OfType<JsonObject>().ToList();
        var primary = providers.Single(p => JsonRead.Str(p["id"]) == "antigravity");
        var extra = providers.Single(p => JsonRead.Str(p["id"]) == "antigravity_3p");

        Assert.Equal(SubscriptionAccount.Of("antigravity", "alice@example.com"), JsonRead.AsString(primary["account"]));
        Assert.Equal(SubscriptionAccount.Of("antigravity_3p", "alice@example.com"), JsonRead.AsString(extra["account"]));
        Assert.Equal("idle", JsonRead.Str(primary["windows"]!.AsArray()[1]!["state"]));

        // Trigger hold on antigravity_3p via Tick, then omit antigravity_3p on next Refresh -> hold drops
        monitor.Tick();
        Assert.True(LimitHolds.Read(_env.AiflowHome).ContainsKey("antigravity_3p"));

        response = new JsonObject
        {
            ["provider"] = "antigravity",
            ["state"] = "ok",
            ["account_id"] = "alice@example.com",
            ["complete"] = true,
            ["note"] = "custom note",
            ["windows"] = new JsonArray(new JsonObject { ["key"] = "five_hour", ["used_percent"] = 10.0, ["resets_at"] = resetIso }),
        };
        var refreshed2 = monitor.Refresh();
        Assert.False(LimitHolds.Read(_env.AiflowHome).ContainsKey("antigravity_3p"));
        var primary2 = refreshed2["providers"]!.AsArray().OfType<JsonObject>().Single(p => JsonRead.Str(p["id"]) == "antigravity");
        Assert.Equal("custom note", JsonRead.AsString(primary2["note"]));
    }

    [Fact]
    public void LimitsMonitorPreservesPriorWindowsOnTransientPluginError()
    {
        var desc = new CliDescriptor(
            "cli-antigravity",
            "1.0.0",
            _env.Dir,
            "CliAntigravity.dll",
            Enabled: true,
            CliId: "antigravity",
            NameText: new CliText("Antigravity CLI", "Antigravity CLI"),
            Abbr: "Ag",
            DefaultOn: false,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(true, false, "none", true, false, false, false, 500_000, ["write"], [], [], null),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: new CliLimitsDescriptor(
                "antigravity",
                new CliText("Antigravity (Gemini)", "Antigravity (Gemini)"),
                new CliText("источник agy", "source agy"),
                ["five_hour", "week"],
                ExtraProviders:
                [
                    new CliExtraLimitsDescriptor(
                        "antigravity_3p",
                        new CliText("Antigravity (Claude/GPT)", "Antigravity (Claude/GPT)"),
                        ["five_hour", "week"],
                        ["claude", "gpt"]),
                ]));
        CliRegistry.Current = new CliRegistry([desc]);

        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var resetIso = Time.Iso(now.AddHours(3));
        var response = new JsonObject
        {
            ["provider"] = "antigravity",
            ["state"] = "ok",
            ["account_id"] = "alice@example.com",
            ["complete"] = true,
            ["windows"] = new JsonArray(
                new JsonObject { ["key"] = "five_hour", ["used_percent"] = 42.0, ["resets_at"] = resetIso }),
            ["additional_providers"] = new JsonArray(new JsonObject
            {
                ["provider"] = "antigravity_3p",
                ["state"] = "ok",
                ["account_id"] = "alice@example.com",
                ["complete"] = true,
                ["windows"] = new JsonArray(
                    new JsonObject { ["key"] = "five_hour", ["used_percent"] = 60.0, ["resets_at"] = resetIso }),
            }),
        };

        CliBridge.Current = new StubCliBridge((_, method, _) => method == "cli.limits" ? response.DeepClone().AsObject() : null);
        var seams = new ServiceSeams { Clock = new FixedTime(now) };
        var monitor = new LimitsMonitor(seams, _env.AiflowHome, () => [], _ => { }, () => null, run: work => work());

        var first = monitor.Refresh();
        var firstPrimary = first["providers"]!.AsArray().OfType<JsonObject>().Single(p => JsonRead.Str(p["id"]) == "antigravity");
        var firstExtra = first["providers"]!.AsArray().OfType<JsonObject>().Single(p => JsonRead.Str(p["id"]) == "antigravity_3p");
        Assert.Equal(42, JsonRead.Int(firstPrimary["windows"]!.AsArray()[0]!["used_percent"]));
        Assert.Equal(60, JsonRead.Int(firstExtra["windows"]!.AsArray()[0]!["used_percent"]));

        // Subsequent transient network error omits windows and additional_providers -> prior windows preserved
        response = new JsonObject
        {
            ["provider"] = "antigravity",
            ["state"] = "network",
            ["error"] = "agy usage timed out",
            ["note"] = "temporary outage",
        };
        var afterError = monitor.Refresh();
        var errPrimary = afterError["providers"]!.AsArray().OfType<JsonObject>().Single(p => JsonRead.Str(p["id"]) == "antigravity");
        var errExtra = afterError["providers"]!.AsArray().OfType<JsonObject>().Single(p => JsonRead.Str(p["id"]) == "antigravity_3p");

        Assert.Equal(42, JsonRead.Int(errPrimary["windows"]!.AsArray()[0]!["used_percent"]));
        Assert.Equal(60, JsonRead.Int(errExtra["windows"]!.AsArray()[0]!["used_percent"]));
        Assert.Equal("temporary outage", JsonRead.AsString(errPrimary["note"]));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubCliBridge(Func<string, string, JsonObject?, JsonObject?> handler) : ICliPluginBridge
    {
        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? args = null, CancellationToken cancellation = default) =>
            Task.FromResult(handler(pluginId, method, args));
    }
}
