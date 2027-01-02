using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.PluginHost.Tests;

public sealed class CliPluginSettingsTests
{
    private static JsonObject BaseCli(JsonNode? settings) => new()
    {
        ["id"] = "demo",
        ["name"] = "Demo CLI",
        ["abbr"] = "DM",
        ["capabilities"] = new JsonObject { ["session"] = true },
        ["settings"] = settings,
    };

    [Fact]
    public void Parse_ValidSettings_ChoiceBoolNumberTextAndLegacyKeys()
    {
        var settings = JsonNode.Parse("""
            [
              {
                "key": "cache_ttl",
                "kind": "choice",
                "roles": ["planner", "worker", "reviewer"],
                "label": { "en": "Cache lifetime", "ru": "Срок кэша" },
                "hint": { "en": "Hint EN", "ru": "Подсказка RU" },
                "default": "",
                "choices": [
                  { "value": "", "label": { "en": "Default", "ru": "По умолчанию" } },
                  { "value": "5m", "label": { "en": "5m", "ru": "5м" } }
                ],
                "legacy_keys": {
                  "planner": "planner_cache_ttl",
                  "worker": "worker_cache_ttl"
                }
              },
              {
                "key": "strict_mode",
                "kind": "bool",
                "roles": ["worker"],
                "label": { "en": "Strict mode" },
                "default": true
              },
              {
                "key": "max_steps",
                "kind": "number",
                "roles": ["planner"],
                "label": { "en": "Max steps" },
                "min": 1,
                "max": 20,
                "unit": { "en": "steps", "ru": "шагов" },
                "default": 5
              },
              {
                "key": "tag",
                "kind": "text",
                "roles": ["reviewer"],
                "label": { "en": "Tag" },
                "placeholder": "v1"
              }
            ]
            """);

        var cli = PluginCli.Parse(BaseCli(settings), [PluginRights.Cli])!;
        Assert.NotNull(cli.Settings);
        Assert.Equal(4, cli.Settings.Count);

        var cache = cli.Settings[0];
        Assert.Equal("cache_ttl", cache.Key);
        Assert.Equal("choice", cache.Kind);
        Assert.Equal(["planner", "worker", "reviewer"], cache.Roles);
        Assert.Equal(2, cache.Choices.Count);
        Assert.Equal("planner_cache_ttl", cache.LegacyKeys!["planner"]);

        var strict = cli.Settings[1];
        Assert.True(strict.Default!.GetValue<bool>());

        var steps = cli.Settings[2];
        Assert.Equal(1, steps.Min);
        Assert.Equal(20, steps.Max);
        Assert.Equal(5, steps.Default!.GetValue<int>());

        var tag = cli.Settings[3];
        Assert.Equal(string.Empty, tag.Default!.GetValue<string>());
        Assert.Equal("v1", tag.Placeholder!.Main);

        // omitted number default clamps to negative max when max < 0
        var negSettings = JsonNode.Parse("""[{"key":"offset","kind":"number","roles":["worker"],"label":{"en":"Offset"},"min":-10,"max":-5}]""");
        var negCli = PluginCli.Parse(BaseCli(negSettings), [PluginRights.Cli])!;
        Assert.Equal(-5, negCli.Settings![0].Default!.GetValue<int>());
    }

    [Theory]
    [InlineData("""[{"key":"BadKey","kind":"text","roles":["worker"],"label":{"en":"X"}}]""")]
    [InlineData("""[{"key":"a","kind":"unknown","roles":["worker"],"label":{"en":"X"}}]""")]
    [InlineData("""[{"key":"a","kind":"text","roles":[],"label":{"en":"X"}}]""")]
    [InlineData("""[{"key":"a","kind":"text","roles":["bogus"],"label":{"en":"X"}}]""")]
    [InlineData("""[{"key":"a","kind":"choice","roles":["worker"],"label":{"en":"X"}}]""")]
    [InlineData("""[{"key":"a","kind":"choice","roles":["worker"],"label":{"en":"X"},"choices":[{"value":"x","label":{"en":"X"}}],"default":"y"}]""")]
    [InlineData("""[{"key":"a","kind":"bool","roles":["worker"],"label":{"en":"X"},"default":"true"}]""")]
    [InlineData("""[{"key":"a","kind":"number","roles":["worker"],"label":{"en":"X"},"min":10,"max":5}]""")]
    [InlineData("""[{"key":"a","kind":"number","roles":["worker"],"label":{"en":"X"},"min":1,"max":5,"default":9}]""")]
    [InlineData("""[{"key":"a","kind":"text","roles":["worker"],"label":{"en":"X"},"legacy_keys":{"planner":"p_a"}}]""")]
    [InlineData("""[{"key":"a","kind":"text","roles":["worker"],"label":{"en":"X"}},{"key":"a","kind":"bool","roles":["worker"],"label":{"en":"Y"}}]""")]
    public void Parse_InvalidSettings_Throws(string settingsJson)
    {
        var settings = JsonNode.Parse(settingsJson);
        Assert.Throws<AiflowError>(() => PluginCli.Parse(BaseCli(settings), [PluginRights.Cli]));
    }
}
