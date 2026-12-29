using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;
using Xunit;

namespace Aiflow.PluginHost.Tests;

public sealed class CliPluginTests
{
    [Fact]
    public void ParseCliManifest_Valid()
    {
        var manifest = PluginManifest.Parse("""
            {
              "id": "cli-sample",
              "name": { "en": "Sample CLI", "ru": "Пример CLI" },
              "version": "1.0.0",
              "api": "1.6",
              "entry": "Sample.dll",
              "rights": ["cli"],
              "cli": {
                "id": "sample",
                "name": { "en": "Sample", "ru": "Пример" },
                "abbr": "SMP",
                "default_on": true,
                "install_hint": "npm i -g sample-cli",
                "capabilities": {
                  "session": true,
                  "reviews": true,
                  "review_mode": "holder",
                  "steers_mid_turn": true,
                  "compact": true,
                  "rewind": false,
                  "resumes_crashed": true,
                  "default_window": 250000,
                  "agent_access": ["read", "write"],
                  "efforts": ["low", "medium", "high"],
                  "fixed_models": ["sample-1"],
                  "model_format": "id"
                },
                "co_author": { "name": "Sample AI", "email": "sample@example.com" },
                "preamble": "preamble.md",
                "hooks": { "events": ["PreToolUse", "PostToolUse"], "plugin_flag": true },
                "harnesses": [
                  { "id": "sample", "name": "Sample", "description": "Sample harness", "assets": "harness" }
                ],
                "limits": {
                  "provider": "sample",
                  "name": "Sample",
                  "source_label": "Sample API",
                  "windows": ["five_hour", "week"]
                }
              }
            }
            """);

        Assert.NotNull(manifest.Cli);
        Assert.Equal("sample", manifest.Cli!.Id);
        Assert.Equal("SMP", manifest.Cli.Abbr);
        Assert.True(manifest.Cli.DefaultOn);
        Assert.True(manifest.Cli.Capabilities.Session);
        Assert.True(manifest.Cli.Capabilities.Reviews);
        Assert.Equal("holder", manifest.Cli.Capabilities.ReviewMode);
        Assert.Equal(250000, manifest.Cli.Capabilities.DefaultWindow);
        Assert.Equal(["read", "write"], manifest.Cli.Capabilities.AgentAccess);
        Assert.Equal("Sample AI", manifest.Cli.CoAuthor?.Name);
        Assert.Equal("preamble.md", manifest.Cli.Preamble);
        Assert.Single(manifest.Cli.Harnesses);
        Assert.Equal("sample", manifest.Cli.Limits?.Provider);
    }

    [Theory]
    [InlineData("custom-foo")]
    [InlineData("all")]
    [InlineData("default")]
    [InlineData("UPPER")]
    [InlineData("con")]
    public void ParseCliManifest_RejectsReservedOrInvalidId(string badId)
    {
        var json = $$"""
            {
              "id": "cli-bad",
              "version": "1.0.0",
              "api": "1.6",
              "entry": "Bad.dll",
              "rights": ["cli"],
              "cli": { "id": "{{badId}}", "abbr": "BD", "capabilities": { "session": true } }
            }
            """;
        Assert.Throws<AiflowError>(() => PluginManifest.Parse(json));
    }

    [Fact]
    public void ParseCliManifest_RequiresRightAndSectionTogether()
    {
        Assert.Throws<AiflowError>(() => PluginManifest.Parse("""
            { "id": "cli-missing-section", "version": "1.0.0", "api": "1.6", "entry": "X.dll", "rights": ["cli"] }
            """));
        Assert.Throws<AiflowError>(() => PluginManifest.Parse("""
            {
              "id": "cli-missing-right",
              "version": "1.0.0",
              "api": "1.6",
              "entry": "X.dll",
              "rights": [],
              "cli": { "id": "sample", "abbr": "SM", "capabilities": { "session": true } }
            }
            """));
    }

    [Fact]
    public void Rights_CliRequiresApi16()
    {
        Assert.NotEmpty(PluginRights.App.TooNew(new PluginApi(1, 5), [PluginRights.Cli]));
        Assert.Empty(PluginRights.App.TooNew(new PluginApi(1, 6), [PluginRights.Cli]));
        Assert.Equal(PluginRights.Cli, PluginRights.App.OfAssembly("Aiflow.Plugin.Cli")?.Name);
    }

    [Fact]
    public void PackageInspector_ValidatesCliPreambleAndHarnessAssets()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aiflow-cli-inspect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Sample.dll"), string.Empty);
            var manifest = PluginManifest.Parse("""
                {
                  "id": "cli-sample",
                  "version": "1.0.0",
                  "api": "1.6",
                  "entry": "Sample.dll",
                  "rights": ["cli"],
                  "cli": {
                    "id": "sample",
                    "abbr": "SM",
                    "capabilities": { "session": true },
                    "preamble": "preamble.md",
                    "harnesses": [{ "id": "sample", "name": "Sample", "assets": "harness" }]
                  }
                }
                """);

            var missing = PackageInspector.Inspect(dir, manifest, PluginRights.App);
            Assert.Contains(missing.Problems, p => p.Contains("preamble.md", StringComparison.Ordinal));
            Assert.Contains(missing.Problems, p => p.Contains("harness", StringComparison.Ordinal));

            File.WriteAllText(Path.Combine(dir, "preamble.md"), "# Preamble\n");
            Directory.CreateDirectory(Path.Combine(dir, "harness"));
            var present = PackageInspector.Inspect(dir, manifest, PluginRights.App);
            Assert.DoesNotContain(present.Problems, p => p.Contains("preamble.md", StringComparison.Ordinal));
            Assert.DoesNotContain(present.Problems, p => p.Contains("harness", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CliAdapterHost_RoundTrip()
    {
        var adapter = new FakeAdapter();
        var inputLines = string.Join('\n',
            """{"type":"open","id":"c1","thread_id":null,"cwd":"/repo","config":{"k":"v"}}""",
            """{"type":"send","id":"c2","text":"hello","busy":false,"source":"user"}""",
            """{"type":"res","req":"r1","ok":true}""",
            """{"type":"compact","id":"c3"}""",
            """{"type":"rewind","id":"c4","thread_id":"thr-1","ref":"ref-0"}""",
            """{"type":"context_usage","id":"c5"}""",
            """{"type":"close","id":"c6"}""") + "\n";

        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(inputLines));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliAdapterHost.RunLoopAsync(adapter, stdin, stdout, stderr);
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, stderr.ToString());

        var messages = stdout.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToList();

        Assert.Contains(messages, m => (string?)m["type"] == "opened" && (string?)m["thread_id"] == "thr-1");
        Assert.Contains(messages, m => (string?)m["type"] == "sent" && (string?)m["result"] == "sent");
        Assert.Contains(messages, m => (string?)m["type"] == "part" && (string?)m["event"]?["text"] == "echo:hello");
        Assert.Contains(messages, m => (string?)m["type"] == "compacted" && (int?)m["after"] == 4200);
        Assert.Contains(messages, m => (string?)m["type"] == "rewound" && (bool?)m["rewound"] == true);
        Assert.Contains(messages, m => (string?)m["type"] == "context" && (int?)m["context"]?["tokens"] == 1000);
        Assert.Contains(messages, m => (string?)m["type"] == "exited" && (string?)m["id"] == "c6");
    }

    private sealed class FakeAdapter : ISessionAdapter
    {
        private IAdapterSink? _sink;

        public Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
        {
            _sink = sink;
            return Task.FromResult(new AdapterOpened
            {
                ThreadId = "thr-1",
                MidTurn = "reported",
                SupportsCompact = true,
                SupportsRewind = true,
                SupportsContextUsage = true,
            });
        }

        public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
        {
            _sink!.TurnStarted("ref-1");
            _sink.Part(new JsonObject { ["kind"] = "text", ["id"] = "1:t1", ["text"] = $"echo:{request.Text}" });
            _sink.TurnEnded("stop");
            return Task.FromResult("sent");
        }

        public Task InterruptAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken) =>
            Task.FromResult<AdapterCompacted?>(new AdapterCompacted { After = 4200 });

        public Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<AdapterRewound?>(new AdapterRewound { ThreadId = "thr-2", Rewound = true });

        public Task<JsonObject?> ContextUsageAsync(CancellationToken cancellationToken) =>
            Task.FromResult<JsonObject?>(new JsonObject { ["kind"] = "context", ["tokens"] = 1000, ["window"] = 200000 });

        public Task CloseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
