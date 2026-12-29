using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;
using Xunit;

namespace Aiflow.Tools.Tests;

public sealed class LegacyEventsAndRegistryTests
{
    [Fact]
    public void LegacyEvents_ParsesPreHolderLogsWithoutPlugins()
    {
        var prev = CliRegistry.Current;
        try
        {
            CliRegistry.Current = new CliRegistry(); // zero installed plugins

            // Qwen legacy log
            var qwenRecord = new JsonObject { ["tool"] = "qwen" };
            var qwenReader = LegacyEvents.For(qwenRecord);
            Assert.IsType<QwenEvents>(qwenReader);

            // Opencode legacy log
            var ocRecord = new JsonObject { ["tool"] = "opencode" };
            Assert.IsType<OpencodeEvents>(LegacyEvents.For(ocRecord));

            // Antigravity legacy log
            var agyRecord = new JsonObject { ["tool"] = "antigravity" };
            Assert.IsType<AntigravityEvents>(LegacyEvents.For(agyRecord));

            // Cursor legacy log
            var cursorRecord = new JsonObject { ["tool"] = "cursor" };
            Assert.IsType<CursorEvents>(LegacyEvents.For(cursorRecord));

            // Modern aiflow-events/1 log
            var modernRecord = new JsonObject { ["tool"] = "any-future-cli", ["format"] = HolderEvents.Format };
            Assert.IsType<HolderEvents>(LegacyEvents.For(modernRecord));

            // Mixed legacy_log: true
            var mixedRecord = new JsonObject
            {
                ["tool"] = "codex",
                ["format"] = HolderEvents.Format,
                [HolderCli.LegacyLog] = true,
            };
            Assert.IsType<MixedEvents>(LegacyEvents.For(mixedRecord));
        }
        finally
        {
            CliRegistry.Current = prev;
        }
    }

    [Fact]
    public void CliRegistry_ResolvesDefaultsAndRefusesCollisions()
    {
        var reg = new CliRegistry();
        var alpha = MakeDescriptor("alpha", "plugin-alpha", defaultOn: false, reviews: true);
        var beta = MakeDescriptor("beta", "plugin-beta", defaultOn: true, reviews: true);
        reg.Register(alpha);
        reg.Register(beta);

        // Prefers default_on: true
        Assert.Equal("beta", reg.ResolveDefaultTool());
        Assert.Equal("beta", reg.ResolveDefaultTool(forReviewer: true));

        // Explicit global default_tool wins
        var cfg = new JsonObject { ["default_tool"] = "alpha", ["default_reviewer_tool"] = "alpha" };
        Assert.Equal("alpha", reg.ResolveDefaultTool(cfg));
        Assert.Equal("alpha", reg.ResolveDefaultTool(cfg, forReviewer: true));

        // Colliding cli.id is refused
        var dupe = MakeDescriptor("alpha", "plugin-other", defaultOn: false, reviews: false);
        Assert.Throws<AiflowError>(() => reg.Register(dupe));

        // Empty registry returns null (never a hardcoded ID)
        var empty = new CliRegistry();
        Assert.Null(empty.ResolveDefaultTool());
        Assert.Null(empty.ResolveDefaultTool(forReviewer: true));

        // Actionable missing-plugin error names the CLI ID
        var err = CliRegistry.MissingPluginError("pi");
        Assert.Contains("pi", err, StringComparison.Ordinal);
    }

    private static CliDescriptor MakeDescriptor(string id, string pluginId, bool defaultOn, bool reviews) =>
        new(id, pluginId, "/tmp/" + pluginId, "1.0.0", true, id, id, id[..2].ToUpperInvariant(), defaultOn,
            null, null, true, reviews, reviews ? "holder" : "none", false, false, false, false, 200_000,
            ["read", "write"], [], [], null, null, null, null, [], false, [], null);
}
