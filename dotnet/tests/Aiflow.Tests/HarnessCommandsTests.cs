using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;

namespace Aiflow.Tests;

/// <summary>Plugin-backed harness commands (<c>plugin update</c>, <c>mcp install</c>, <c>update --harness</c>).</summary>
public sealed class HarnessCommandsTests : CliCase
{
    [Theory]
    [InlineData("plugin", "update")]
    [InlineData("mcp", "install")]
    [InlineData("plugin", "update", "--harness", "cursor")]
    [InlineData("mcp", "install", "--harness", "cursor")]
    [InlineData("update", "--harness", "cursor")]
    public void A_missing_or_unknown_harness_is_an_error_that_lists_the_known_ones(params string[] args)
    {
        var (code, stdout, stderr) = Run(args);

        Assert.Equal((1, string.Empty), (code, stdout));
        Assert.Contains("claude-code", stderr);
        Assert.Contains("opencode", stderr);
        Assert.Empty(Runner.Calls);
    }

    [Fact]
    public void Plugin_update_routes_through_the_cli_plugin_bridge()
    {
        var bridge = new TestCliPlugins.FakeBridge((pluginId, method, payload) =>
            method == "cli.harness_update"
                ? new JsonObject { ["ok"] = true, ["message"] = "updated claude-code plugin" }
                : new JsonObject { ["ok"] = true });
        CliBridge.Current = bridge;

        var (code, stdout, stderr) = Run("plugin", "update", "--harness", "claude-code");

        Assert.Equal((0, string.Empty), (code, stderr));
        Assert.Contains("updated claude-code plugin", stdout);
        Assert.Contains(bridge.Calls, c => c.PluginId == "cli-claude" && c.Method == "cli.harness_update");
    }

    [Fact]
    public void Mcp_install_routes_through_the_cli_plugin_bridge()
    {
        var bridge = new TestCliPlugins.FakeBridge((pluginId, method, payload) =>
            method == "cli.mcp_install"
                ? new JsonObject { ["ok"] = true, ["message"] = "installed mcp for claude-code" }
                : new JsonObject { ["ok"] = true });
        CliBridge.Current = bridge;

        var (code, stdout, stderr) = Run("mcp", "install", "--harness", "claude-code");

        Assert.Equal((0, string.Empty), (code, stderr));
        Assert.Contains("installed mcp for claude-code", stdout);
        Assert.Contains(bridge.Calls, c => c.PluginId == "cli-claude" && c.Method == "cli.mcp_install");
    }
}
