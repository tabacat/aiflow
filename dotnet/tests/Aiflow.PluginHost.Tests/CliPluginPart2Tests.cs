using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using Xunit;

namespace Aiflow.PluginHost.Tests;

public sealed class CliPluginPart2Tests
{
    [Fact]
    public void Harness_operation_flags_are_strict_opt_in_and_parse_install_command_and_session_hint()
    {
        var json = AiflowJson.Parse("""
        {
          "id": "pi",
          "name": { "en": "Pi Agent", "ru": "Агент Pi" },
          "abbr": "PI",
          "session_hint": { "en": "Pi session hint", "ru": "Подсказка Pi" },
          "capabilities": { "session": true, "reviews": true, "review_mode": "holder" },
          "harnesses": [
            {
              "id": "pi-default",
              "name": "Pi Default",
              "description": "Default flags"
            },
            {
              "id": "pi-full",
              "name": "Pi Full",
              "description": "Explicit opt-in",
              "plugin_install": true,
              "plugin_update": true,
              "mcp_install": true,
              "install_command": "pi plugin install aiflow"
            }
          ]
        }
        """)!;

        var cli = PluginCli.Parse(json, [PluginRights.Cli])!;
        Assert.NotNull(cli.SessionHint);
        Assert.Equal("Pi session hint", cli.SessionHint!.In("en"));
        Assert.Equal("Подсказка Pi", cli.SessionHint!.In("ru"));

        Assert.Equal(2, cli.Harnesses.Count);
        var def = cli.Harnesses[0];
        Assert.False(def.PluginInstall);
        Assert.False(def.PluginUpdate);
        Assert.False(def.McpInstall);
        Assert.Null(def.InstallCommand);

        var full = cli.Harnesses[1];
        Assert.True(full.PluginInstall);
        Assert.True(full.PluginUpdate);
        Assert.True(full.McpInstall);
        Assert.Equal("pi plugin install aiflow", full.InstallCommand);
    }
}
