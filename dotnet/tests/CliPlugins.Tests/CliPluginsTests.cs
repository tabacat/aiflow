using System.Text.Json.Nodes;
using Aiflow.PluginHost;

namespace CliPlugins.Tests;

public sealed class CliPluginsTests
{
    [Theory]
    [InlineData("CliPi")]
    [InlineData("CliQwen")]
    [InlineData("CliAntigravity")]
    [InlineData("CliCursor")]
    public void BuiltPlugin_PassesPluginCheck(string pluginFolder)
    {
        var outputDir = ResolveBuiltPluginDir(pluginFolder);
        Assert.True(File.Exists(Path.Combine(outputDir, "plugin.json")), $"Missing plugin.json in {outputDir}");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = PluginCheck.Run(outputDir, stdout, stderr);

        Assert.True(exit == 0, $"PluginCheck failed for {pluginFolder}:\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("plugin: ok ", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CliPiManifest_DeclaresHarnessOptInFlagsAndSessionHint()
    {
        var outputDir = ResolveBuiltPluginDir("CliPi");
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(outputDir, "plugin.json"))) as JsonObject;
        Assert.NotNull(root);
        Assert.Equal("1.6", root["api"]?.GetValue<string>());
        Assert.Equal("cli-pi", root["id"]?.GetValue<string>());

        var cli = root["cli"] as JsonObject;
        Assert.NotNull(cli);
        Assert.Equal("pi", cli["id"]?.GetValue<string>());

        var sessionHint = cli["session_hint"] as JsonObject;
        Assert.NotNull(sessionHint);
        Assert.False(string.IsNullOrWhiteSpace(sessionHint["en"]?.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(sessionHint["ru"]?.GetValue<string>()));

        var harnesses = cli["harnesses"] as JsonArray;
        Assert.NotNull(harnesses);
        var piHarness = Assert.Single(harnesses) as JsonObject;
        Assert.NotNull(piHarness);
        Assert.Equal("pi", piHarness["id"]?.GetValue<string>());
        Assert.True(piHarness["plugin_install"]?.GetValue<bool>());
        Assert.True(piHarness["plugin_update"]?.GetValue<bool>());
        Assert.True(piHarness["mcp_install"]?.GetValue<bool>());
    }

    [Theory]
    [InlineData("CliQwen", "cli-qwen", "qwen", true, true, true, false)]
    [InlineData("CliAntigravity", "cli-antigravity", "antigravity", true, true, true, false)]
    [InlineData("CliCursor", "cli-cursor", "cursor", false, false, false, false)]
    public void Part3PluginManifests_DeclareApi17AndOptInFlags(
        string pluginFolder,
        string expectedPluginId,
        string expectedCliId,
        bool hasHooksPluginFlag,
        bool hasHarness,
        bool expectedInstallUpdate,
        bool expectedMcpInstall)
    {
        var outputDir = ResolveBuiltPluginDir(pluginFolder);
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(outputDir, "plugin.json"))) as JsonObject;
        Assert.NotNull(root);
        Assert.Equal("1.7", root["api"]?.GetValue<string>());
        Assert.Equal(expectedPluginId, root["id"]?.GetValue<string>());

        var cli = root["cli"] as JsonObject;
        Assert.NotNull(cli);
        Assert.Equal(expectedCliId, cli["id"]?.GetValue<string>());

        if (hasHooksPluginFlag)
        {
            var hooks = cli["hooks"] as JsonObject;
            Assert.NotNull(hooks);
            Assert.True(hooks["plugin_flag"]?.GetValue<bool>());
        }

        if (hasHarness)
        {
            var harnesses = cli["harnesses"] as JsonArray;
            Assert.NotNull(harnesses);
            var h = Assert.Single(harnesses) as JsonObject;
            Assert.NotNull(h);
            Assert.Equal(expectedInstallUpdate, h["plugin_install"]?.GetValue<bool>());
            Assert.Equal(expectedInstallUpdate, h["plugin_update"]?.GetValue<bool>());
            Assert.Equal(expectedMcpInstall, h["mcp_install"]?.GetValue<bool>());
        }
        else
        {
            Assert.Null(cli["harnesses"]);
        }
    }

    internal static string ResolveBuiltPluginDir(string pluginFolder)
    {
        var baseDir = AppContext.BaseDirectory;
        var config = baseDir.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";

        var dir = new DirectoryInfo(baseDir);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "app-plugins", pluginFolder, "bin", config, "net10.0");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            var fallback = Path.Combine(dir.FullName, "app-plugins", pluginFolder, "bin", config == "Release" ? "Debug" : "Release", "net10.0");
            if (Directory.Exists(fallback))
            {
                return fallback;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate built output directory for app plugin '{pluginFolder}' starting from '{baseDir}'.");
    }
}
