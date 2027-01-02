using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools;
using Aiflow.Tools.Sessions;

namespace Aiflow.View.Tests;

[Collection(ProcessStateCollection.Name)]
public sealed class LimitEfficiencyTests : ViewCase
{
    private static readonly DateTimeOffset BaseTime = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Groups_jittered_resets_at_within_60s_and_computes_per_percent_metrics()
    {
        var resets1 = BaseTime.AddHours(2);
        var resets2 = resets1.AddSeconds(42);
        var samples = new List<LimitSample>
        {
            new("claude", "acc1", "Max", "five_hour", resets1, null, 10, BaseTime.AddHours(-2)),
            new("claude", "acc1", "Max", "five_hour", resets2, null, 25, BaseTime.AddMinutes(-10)),
        };
        var events = new List<LimitEfficiency.UsageEvent>
        {
            new("claude", "claude-opus-4-6", BaseTime.AddHours(-2).AddMinutes(15), 2_000_000, 20_000_000, 30.0),
            new("claude", "claude-sonnet-4-6", BaseTime.AddMinutes(-20), 500_000, 5_000_000, 5.0),
        };

        var result = LimitEfficiency.Aggregate(samples, events, BaseTime.AddDays(-7), BaseTime);

        Assert.Equal(5, (double)result["min_percent"]!);
        var summary = Assert.Single(result["summary"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("claude", (string?)summary["provider"]);
        Assert.Equal("five_hour", (string?)summary["window"]);
        Assert.Equal("Max", (string?)summary["plan"]);
        Assert.Equal(1, (int)summary["windows_count"]!);
        Assert.Equal(1.4, (double)summary["median_cost_per_percent"]!);
        Assert.Equal(100_000, (double)summary["median_tokens_no_cache_per_percent"]!);
        Assert.Equal(1_000_000, (double)summary["median_tokens_all_per_percent"]!);
        Assert.Equal(25, (double)summary["current_used_percent"]!);
        Assert.Equal(1.4, (double)summary["current_cost_per_percent"]!);
        Assert.Equal(100_000, (double)summary["current_tokens_no_cache_per_percent"]!);

        var models = summary["models"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(2, models.Count);
        Assert.Equal("claude-opus-4-6", (string?)models[0]["model"]);
        Assert.Equal(0.8, (double)models[0]["share"]!);
        Assert.Equal("claude-sonnet-4-6", (string?)models[1]["model"]);
        Assert.Equal(0.2, (double)models[1]["share"]!);

        var win = Assert.Single(result["windows"]!.AsArray().OfType<JsonObject>());
        Assert.True((bool)win["current"]!);
        Assert.Equal(Time.Iso(resets2), (string?)win["resets_at"]);
        Assert.Equal(0, (double)win["unexplained_percent"]!);
    }

    [Fact]
    public void Splits_window_on_redeemed_drop_greater_than_5_points()
    {
        var resets = BaseTime.AddHours(2);
        var dropAt = BaseTime.AddMinutes(-30);
        var samples = new List<LimitSample>
        {
            new("claude", "acc1", "Max", "five_hour", resets, null, 20, BaseTime.AddHours(-2)),
            new("claude", "acc1", "Max", "five_hour", resets, null, 40, BaseTime.AddHours(-1)),
            new("claude", "acc1", "Max", "five_hour", resets, null, 10, dropAt),
            new("claude", "acc1", "Max", "five_hour", resets, null, 20, BaseTime.AddMinutes(-5)),
        };
        var events = new List<LimitEfficiency.UsageEvent>
        {
            new("claude", "claude-opus-4-6", BaseTime.AddMinutes(-90), 4_000_000, 40_000_000, 80.0),
            new("claude", "claude-opus-4-6", BaseTime.AddMinutes(-15), 1_000_000, 10_000_000, 20.0),
        };

        var result = LimitEfficiency.Aggregate(samples, events, BaseTime.AddDays(-7), BaseTime);

        var windows = result["windows"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(2, windows.Count);
        var current = Assert.Single(windows, w => (bool)w["current"]!);
        var prior = Assert.Single(windows, w => !(bool)w["current"]!);

        Assert.Equal(Time.Iso(dropAt), (string?)current["started_at"]);
        Assert.Equal(20, (double)current["used_percent"]!);
        Assert.Equal(1_000_000, (long)current["tokens_no_cache"]!);
        Assert.Equal(1.0, (double)current["cost_per_percent"]!);

        Assert.Equal(40, (double)prior["used_percent"]!);
        Assert.Equal(4_000_000, (long)prior["tokens_no_cache"]!);
        Assert.Equal(2.0, (double)prior["cost_per_percent"]!);

        var summary = Assert.Single(result["summary"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(2, (int)summary["windows_count"]!);
        Assert.Equal(1.5, (double)summary["median_cost_per_percent"]!);
    }

    [Fact]
    public void Keeps_complete_month_window_that_started_before_since_on_short_period()
    {
        var resets = BaseTime.AddDays(5);
        var monthStart = LimitWindowLength.StartedAt("month", resets);
        var since = BaseTime.AddDays(-7);
        Assert.True(monthStart < since);

        var samples = new List<LimitSample>
        {
            new("opencode", "acc1", "Go", "month", resets, null, 15, monthStart.AddDays(2)),
            new("opencode", "acc1", "Go", "month", resets, null, 50, BaseTime.AddHours(-1)),
        };
        var events = new List<LimitEfficiency.UsageEvent>
        {
            new("opencode", "opencode-go/deepseek-v4.1-flash", monthStart.AddDays(1), 500_000, 1_000_000, 10.0),
            new("opencode", "opencode-go/deepseek-v4.1-flash", BaseTime.AddDays(-2), 500_000, 1_000_000, 10.0),
        };

        var result = LimitEfficiency.Aggregate(samples, events, since, BaseTime);

        var win = Assert.Single(result["windows"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("month", (string?)win["window"]);
        Assert.Equal(1_000_000, (long)win["tokens_no_cache"]!);
        Assert.Equal(0.4, (double)win["cost_per_percent"]!);
    }

    [Fact]
    public void Excludes_windows_below_5_percent_from_medians_but_shows_current_percent()
    {
        var pastResets = BaseTime.AddHours(-1);
        var currResets = BaseTime.AddHours(4);
        var samples = new List<LimitSample>
        {
            new("claude", "acc1", "Max", "five_hour", pastResets, null, 20, BaseTime.AddHours(-2)),
            new("claude", "acc1", "Max", "five_hour", currResets, null, 3, BaseTime.AddMinutes(-5)),
        };
        var events = new List<LimitEfficiency.UsageEvent>
        {
            new("claude", "claude-opus-4-6", BaseTime.AddHours(-3), 2_000_000, 20_000_000, 40.0),
            new("claude", "claude-opus-4-6", BaseTime.AddMinutes(-10), 100_000, 1_000_000, 2.0),
        };

        var result = LimitEfficiency.Aggregate(samples, events, BaseTime.AddDays(-7), BaseTime);

        var win = Assert.Single(result["windows"]!.AsArray().OfType<JsonObject>());
        Assert.False((bool)win["current"]!);
        Assert.Equal(20, (double)win["used_percent"]!);

        var summary = Assert.Single(result["summary"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(1, (int)summary["windows_count"]!);
        Assert.Equal(2.0, (double)summary["median_cost_per_percent"]!);
        Assert.Equal(3, (double)summary["current_used_percent"]!);
        Assert.Null(summary["current_cost_per_percent"]);
        Assert.Null(summary["current_tokens_no_cache_per_percent"]);
    }

    [Fact]
    public void Includes_current_window_below_5_percent_in_summary_when_no_qualifying_windows_exist()
    {
        var currResets = BaseTime.AddHours(4);
        var samples = new List<LimitSample>
        {
            new("claude", "acc1", "Max", "five_hour", currResets, null, 3.2, BaseTime.AddMinutes(-5)),
        };
        var events = new List<LimitEfficiency.UsageEvent>
        {
            new("claude", "claude-opus-4-6", BaseTime.AddMinutes(-10), 100_000, 1_000_000, 2.0),
        };

        var result = LimitEfficiency.Aggregate(samples, events, BaseTime.AddDays(-7), BaseTime);

        Assert.Empty(result["windows"]!.AsArray());
        var summary = Assert.Single(result["summary"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("claude", (string?)summary["provider"]);
        Assert.Equal("five_hour", (string?)summary["window"]);
        Assert.Equal(0, (int)summary["windows_count"]!);
        Assert.Null(summary["median_cost_per_percent"]);
        Assert.Null(summary["median_tokens_no_cache_per_percent"]);
        Assert.Null(summary["median_tokens_all_per_percent"]);
        Assert.Equal(3.2, (double)summary["current_used_percent"]!);
        Assert.Null(summary["current_cost_per_percent"]);
        Assert.Null(summary["current_tokens_no_cache_per_percent"]);
        Assert.Empty(summary["models"]!.AsArray());
    }

    [Fact]
    public void Tracks_unexplained_percent_and_handles_unpriced_models()
    {
        var resets = BaseTime.AddHours(2);
        var samples = new List<LimitSample>
        {
            new("codex", "acc1", "Plus", "five_hour", resets, null, 10, BaseTime.AddHours(-2)),
            new("codex", "acc1", "Plus", "five_hour", resets, null, 18, BaseTime.AddHours(-1)),
            new("codex", "acc1", "Plus", "five_hour", resets, null, 25, BaseTime.AddMinutes(-10)),
        };
        var events = new List<LimitEfficiency.UsageEvent>
        {
            // activity only in (t2, t3], none in (t1, t2] so +8% is unexplained
            new("codex", "gpt-5.4", BaseTime.AddMinutes(-30), 250_000, 1_000_000, null),
        };

        var result = LimitEfficiency.Aggregate(samples, events, BaseTime.AddDays(-7), BaseTime);

        var win = Assert.Single(result["windows"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(8.0, (double)win["unexplained_percent"]!);
        Assert.Null(win["cost"]);
        Assert.Null(win["cost_per_percent"]);
        Assert.Equal(10_000, (double)win["tokens_no_cache_per_percent"]!);

        var summary = Assert.Single(result["summary"]!.AsArray().OfType<JsonObject>());
        Assert.Null(summary["median_cost_per_percent"]);
        Assert.Null(summary["current_cost_per_percent"]);
        Assert.Equal(10_000, (double)summary["median_tokens_no_cache_per_percent"]!);
    }

    [Fact]
    public void Build_deduplicates_resumed_session_messages_prices_reviewer_with_RunCost_and_resolves_tools()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedClock(now);
        var resets = now.AddHours(2);

        // Resumed Claude task sessions sharing message ID "m1", plus coordinator session sharing "m1"
        Env.Transcript("s-1.jsonl", string.Join("\n",
            Message("m1", "claude-opus-4-6", now.AddHours(-2), input: 100_000, output: 20_000, cacheRead: 500_000, cacheWrite: 10_000)) + "\n");
        Env.Transcript("s-2.jsonl", string.Join("\n",
            Message("m1", "claude-opus-4-6", now.AddHours(-2), input: 100_000, output: 20_000, cacheRead: 500_000, cacheWrite: 10_000),
            Message("m2", "claude-sonnet-4-6", now.AddHours(-1), input: 50_000, output: 10_000, cacheRead: 200_000, cacheWrite: 0)) + "\n");
        Env.Transcript("c-1.jsonl", string.Join("\n",
            Message("m1", "claude-opus-4-6", now.AddHours(-2), input: 100_000, output: 20_000, cacheRead: 500_000, cacheWrite: 10_000),
            Message("m3", "claude-sonnet-4-6", now.AddMinutes(-40), input: 40_000, output: 5_000, cacheRead: 100_000, cacheWrite: 0)) + "\n");
        // Task session with explicit tool field ("antigravity")
        Env.Transcript("s-ag.jsonl", string.Join("\n",
            Message("m-ag", "gemini-4-neon", now.AddMinutes(-35), input: 30_000, output: 10_000, cacheRead: 50_000, cacheWrite: 0)) + "\n");

        // Hosted Codex session (resolved via HostedSessions.ToolOf)
        const string hostedCodexSid = "codex-0000abcd";
        var hostedDir = Path.GetDirectoryName(HostedSessions.RecordPath(hostedCodexSid))!;
        Directory.CreateDirectory(hostedDir);
        AiflowJson.Write(HostedSessions.RecordPath(hostedCodexSid), new JsonObject { ["format"] = "takt-events/1" });
        File.WriteAllText(HostedSessions.EventLog(hostedCodexSid), string.Join("\n",
            new JsonObject { ["kind"] = "turn_start", ["turn"] = 1, ["at"] = Time.Iso(now.AddMinutes(-25)), ["model"] = "gpt-5.4" }.ToJsonString(),
            new JsonObject { ["kind"] = "usage", ["input"] = 120_000, ["output"] = 30_000, ["cache_read"] = 20_000, ["cache_write"] = 0 }.ToJsonString(),
            new JsonObject { ["kind"] = "turn_end" }.ToJsonString()) + "\n");

        Add("t1", new JsonObject
        {
            ["sessions"] = new JsonObject
            {
                ["worker"] = new JsonArray(
                    new JsonObject { ["id"] = "s-1", ["session_id"] = "s-1" },
                    new JsonObject { ["id"] = "s-2", ["session_id"] = "s-2" },
                    new JsonObject { ["id"] = hostedCodexSid, ["session_id"] = hostedCodexSid },
                    new JsonObject { ["id"] = "s-ag", ["session_id"] = "s-ag", ["tool"] = "antigravity" }),
            },
        });
        AiflowJson.Write(Path.Combine(Store.Runs, "coordinator.json"), new JsonObject
        {
            ["sessions"] = new JsonObject { ["c-1"] = new JsonObject() },
        });

        // Reviewer runs: default opencode with reported cost, hosted codex, explicit tool antigravity, and 0-token one-shot (ignored)
        var runsDir = Path.Combine(Store.Runs, "t1");
        Directory.CreateDirectory(runsDir);
        AiflowJson.Write(Path.Combine(runsDir, "reviewer.json"), new JsonObject
        {
            ["runs"] = new JsonArray(
                new JsonObject
                {
                    ["at"] = Time.Iso(now.AddMinutes(-30)),
                    ["model"] = "opencode-go/deepseek-v4.1-flash",
                    ["input"] = 80_000,
                    ["output"] = 20_000,
                    ["cache_read"] = 100_000,
                    ["cache_write"] = 0,
                    ["cost"] = 1.25,
                },
                new JsonObject
                {
                    ["at"] = Time.Iso(now.AddMinutes(-22)),
                    ["hosted_sid"] = "codex-0000beef",
                    ["model"] = "gpt-5.4",
                    ["input"] = 40_000,
                    ["output"] = 10_000,
                    ["cache_read"] = 50_000,
                    ["cache_write"] = 0,
                },
                new JsonObject
                {
                    ["at"] = Time.Iso(now.AddMinutes(-21)),
                    ["tool"] = "antigravity",
                    ["model"] = "gemini-4-neon",
                    ["input"] = 15_000,
                    ["output"] = 5_000,
                    ["cache_read"] = 10_000,
                    ["cache_write"] = 0,
                },
                new JsonObject
                {
                    ["at"] = Time.Iso(now.AddMinutes(-20)),
                    ["model"] = "opencode-go/deepseek-v4.1-flash",
                    ["input"] = 0,
                    ["output"] = 0,
                    ["cache_read"] = 0,
                    ["cache_write"] = 0,
                    ["cost"] = 0.0,
                }),
        });

        var samples = new List<LimitSample>
        {
            new("claude", "acc1", "Max", "five_hour", resets, null, 10, now.AddMinutes(-10)),
            new("opencode", "acc2", "Go", "five_hour", resets, null, 25, now.AddMinutes(-10)),
            new("codex", "acc3", "Pro", "five_hour", resets, null, 20, now.AddMinutes(-10)),
            new("antigravity", "acc4", null, "five_hour", resets, null, 10, now.AddMinutes(-10)),
        };

        var prices = new Dictionary<string, Price>(StringComparer.Ordinal)
        {
            ["claude-opus-4-6"] = new Price(15, 75, 1.5),
            ["claude-sonnet-4-6"] = new Price(3, 15, 0.3),
            ["gemini-4-neon"] = Prices.ModelPrice("gemini-4-neon", Prices.Table())!.Value,
        };

        var resolved = LimitEfficiency.Build(
            [Store],
            samples,
            days: 7,
            clock: clock,
            prices: prices,
            resolveSubscription: (tool, _) => tool is "claude" or "opencode" or "codex" or "antigravity" ? tool : null);

        var windows = resolved["windows"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(4, windows.Count);

        var claudeWin = Assert.Single(windows, w => (string?)w["provider"] == "claude");
        // m1 (130k) + m2 (60k) + m3 (45k) = 235k (m1 counted once across s-1, s-2, c-1)
        Assert.Equal(235_000, (long)claudeWin["tokens_no_cache"]!);
        Assert.Equal(1_035_000, (long)claudeWin["tokens_all"]!);

        var opencodeWin = Assert.Single(windows, w => (string?)w["provider"] == "opencode");
        Assert.Equal(100_000, (long)opencodeWin["tokens_no_cache"]!);
        Assert.Equal(200_000, (long)opencodeWin["tokens_all"]!);
        // Reported cost 1.25 is preserved by Prices.RunCost even though model is not in prices table
        Assert.Equal(1.25, (double)opencodeWin["cost"]!);
        Assert.Equal(0.05, (double)opencodeWin["cost_per_percent"]!);

        var codexWin = Assert.Single(windows, w => (string?)w["provider"] == "codex");
        // Hosted task turn: input 120k - cache_read 20k = 100k + output 30k = 130k no-cache (150k all);
        // Hosted reviewer run: input 40k + output 10k = 50k no-cache (100k all) -> 180k no-cache, 250k all
        Assert.Equal(180_000, (long)codexWin["tokens_no_cache"]!);
        Assert.Equal(250_000, (long)codexWin["tokens_all"]!);

        var agWin = Assert.Single(windows, w => (string?)w["provider"] == "antigravity");
        // Explicit-tool task session: 40k no-cache (90k all) + explicit-tool reviewer run: 20k no-cache (30k all)
        Assert.Equal(60_000, (long)agWin["tokens_no_cache"]!);
        Assert.Equal(120_000, (long)agWin["tokens_all"]!);
        Assert.Equal(0.369, (double)agWin["cost"]!, 4);
        Assert.Equal(0.0369, (double)agWin["cost_per_percent"]!, 4);
    }

    private static string Message(string id, string model, DateTimeOffset at, long input, long output, long cacheRead, long cacheWrite) =>
        new JsonObject
        {
            ["type"] = "assistant",
            ["timestamp"] = Time.Iso(at),
            ["message"] = new JsonObject
            {
                ["id"] = id,
                ["model"] = model,
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = input,
                    ["output_tokens"] = output,
                    ["cache_read_input_tokens"] = cacheRead,
                    ["cache_creation_input_tokens"] = cacheWrite,
                },
            },
        }.ToJsonString();
}
