using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;

namespace Aiflow.PluginHost.Tests;

public sealed class CliPluginPart3Tests
{
    [Fact]
    public void PluginApiCurrentIs17AndAccepts16And17WhileRejecting18()
    {
        Assert.Equal(1, PluginApi.Current.Major);
        Assert.True(PluginApi.Current.Minor >= 7);
        Assert.Null(new PluginApi(1, 6).Problem(PluginApi.Current));
        Assert.Null(new PluginApi(1, 7).Problem(PluginApi.Current));
        Assert.NotNull(new PluginApi(1, PluginApi.Current.Minor + 1).Problem(PluginApi.Current));
        Assert.NotNull(new PluginApi(2, 0).Problem(PluginApi.Current));
    }

    [Fact]
    public void PluginCliParsesMultiProviderLimitsAndGenericHooksGuardMetadata()
    {
        var cliNode = JsonNode.Parse("""
            {
              "id": "antigravity",
              "name": "Antigravity CLI",
              "abbr": "Ag",
              "capabilities": { "session": true, "reviews": false },
              "hooks": {
                "events": ["search-guard", "prompt", "inbox"],
                "plugin_flag": true,
                "search_guard": true,
                "subagent_guard_bypass": true,
                "read_guard": { "default_budget": 4, "worker_budget": 8, "reason_template": "read {path} #{count}/{budget}" },
                "search_guard_reason": "search {found} ({mark})"
              },
              "limits": {
                "provider": "antigravity",
                "name": "Antigravity (Gemini)",
                "windows": ["five_hour", "week"],
                "extra_providers": [
                  {
                    "provider": "antigravity_3p",
                    "name": "Antigravity (Claude/GPT)",
                    "windows": ["five_hour", "week"],
                    "model_prefixes": ["claude", "gpt", "openai/"]
                  }
                ]
              }
            }
            """);

        var parsed = PluginCli.Parse(cliNode, [PluginRights.Cli]);
        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.Hooks);
        Assert.True(parsed.Hooks!.SearchGuard);
        Assert.True(parsed.Hooks.SubagentGuardBypass);
        Assert.Equal(4, parsed.Hooks.ReadGuard!.DefaultBudget);
        Assert.Equal(8, parsed.Hooks.ReadGuard.WorkerBudget);
        Assert.Equal("read {path} #{count}/{budget}", parsed.Hooks.ReadGuard.ReasonTemplate);
        Assert.Equal("search {found} ({mark})", parsed.Hooks.SearchGuardReason);

        Assert.NotNull(parsed.Limits);
        Assert.Equal("antigravity", parsed.Limits!.Provider);
        var extra = Assert.Single(parsed.Limits.ExtraProviders!);
        Assert.Equal("antigravity_3p", extra.Provider);
        Assert.Equal(["claude", "gpt", "openai/"], extra.ModelPrefixes);
    }

    [Fact]
    public void PluginCliRejectsInvalidReadGuardBudgetAndDuplicateExtraProvider()
    {
        var badBudget = JsonNode.Parse("""
            {
              "id": "demo",
              "name": "Demo",
              "abbr": "Dm",
              "capabilities": { "session": true },
              "hooks": { "events": ["search-guard"], "read_guard": { "default_budget": 99 } }
            }
            """);
        Assert.Throws<AiflowError>(() => PluginCli.Parse(badBudget, [PluginRights.Cli]));

        var dupProvider = JsonNode.Parse("""
            {
              "id": "demo",
              "name": "Demo",
              "abbr": "Dm",
              "capabilities": { "session": true },
              "limits": {
                "provider": "demo",
                "windows": ["five_hour"],
                "extra_providers": [{ "provider": "demo", "name": "Dup", "windows": ["five_hour"] }]
              }
            }
            """);
        Assert.Throws<AiflowError>(() => PluginCli.Parse(dupProvider, [PluginRights.Cli]));
    }
}
