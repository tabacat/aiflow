using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Service.Limits;

namespace Aiflow.Service.Tests;

[Collection(ServiceCollection.Name)]
public sealed class LimitsMonitorSamplesTests : IDisposable
{
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;
    private readonly ICliPluginBridge? _prevBridge = CliBridge.Current;
    private readonly string _home;

    public LimitsMonitorSamplesTests()
    {
        _home = Path.Combine(Path.GetTempPath(), "aiflow-lim-samples-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
    }

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        CliBridge.Current = _prevBridge;
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Records_only_fresh_active_ok_windows_and_skips_error_not_started_and_expired()
    {
        var now = new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var seams = new ServiceSeams { Clock = clock, ShowToasts = _ => { } };
        using var store = SessionStore.Open(_home, _ => { })!;
        Assert.NotNull(store);

        var desc = new CliDescriptor(
            PluginId: "cli-test",
            PluginVersion: "1.0.0",
            PluginFolder: "/tmp/cli-test",
            PluginEntry: "CliTest.dll",
            Enabled: true,
            CliId: "testcli",
            NameText: new CliText("Test CLI", "Test CLI"),
            Abbr: "TC",
            DefaultOn: true,
            InstallHintText: new CliText("install", "install"),
            SessionHintText: null,
            Capabilities: new CliCapabilities(
                Session: true,
                Reviews: false,
                ReviewMode: "holder",
                SteersMidTurn: false,
                Compact: false,
                Rewind: false,
                ResumesCrashed: false,
                DefaultWindow: 200_000,
                AgentAccess: ["read"],
                Efforts: [],
                FixedModels: [],
                ModelFormat: "provider/model"),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: new CliLimitsDescriptor(
                "testsub",
                new CliText("Test Sub", "Test Sub"),
                new CliText("Test Source", "Test Source"),
                ["five_hour", "week", "month"]));
        CliRegistry.Current = new CliRegistry([desc]);

        JsonObject response = new()
        {
            ["state"] = "ok",
            ["plan"] = "Pro",
            ["account_id"] = "user-1",
            ["fetched_at"] = Time.Iso(now.AddMinutes(-1)),
            ["windows"] = new JsonArray(
                // active and fresh -> should be recorded
                new JsonObject { ["key"] = "five_hour", ["used_percent"] = 32.5, ["resets_at"] = Time.Iso(now.AddHours(3)) },
                // not_started -> must be skipped
                new JsonObject { ["key"] = "week", ["used_percent"] = 0, ["resets_at"] = Time.Iso(now.AddDays(5)), ["not_started"] = true },
                // expired (resets_at <= now) -> must be skipped
                new JsonObject { ["key"] = "month", ["used_percent"] = 88, ["resets_at"] = Time.Iso(now.AddMinutes(-2)) }),
        };

        CliBridge.Current = new FakeBridge((_, _) => response);
        var monitor = new LimitsMonitor(seams, _home, () => [], _ => { }, () => null, run: a => a(), sessionStore: () => store);

        monitor.Tick();

        var recorded = monitor.Samples(now.AddDays(-1));
        var sample = Assert.Single(recorded);
        Assert.Equal("testsub", sample.Provider);
        Assert.Equal("five_hour", sample.Window);
        Assert.Equal("Pro", sample.Plan);
        Assert.Equal(32.5, sample.UsedPercent);

        // Next poll returns an error status -> must not record any new sample
        clock.Advance(LimitsMonitor.FetchEvery + TimeSpan.FromMinutes(1));
        response = new JsonObject
        {
            ["state"] = LimitReasons.Network,
            ["fetched_at"] = Time.Iso(clock.GetUtcNow()),
            ["windows"] = new JsonArray(
                new JsonObject { ["key"] = "five_hour", ["used_percent"] = 50, ["resets_at"] = Time.Iso(clock.GetUtcNow().AddHours(2)) }),
        };

        monitor.Tick();

        Assert.Single(monitor.Samples(now.AddDays(-1)));
    }

    private sealed class FakeBridge(Func<string, string, JsonObject?> handler) : ICliPluginBridge
    {
        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload, CancellationToken ct) =>
            Task.FromResult(handler(pluginId, method));
    }

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
