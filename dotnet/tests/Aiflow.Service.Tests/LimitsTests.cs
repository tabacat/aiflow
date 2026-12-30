using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service.Limits;

namespace Aiflow.Service.Tests;

/// <summary>The window states against the clock: idle, out, high, pace, ok, the target and the run-out time.</summary>
[Collection(ServiceCollection.Name)]
public sealed class LimitStatesTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly Aiflow.Core.CliTools.CliRegistry _savedRegistry;

    public LimitStatesTests()
    {
        _savedRegistry = Aiflow.Core.CliTools.CliRegistry.Current;
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Testing.TestCliPlugins.DefaultRegistry();
    }

    public void Dispose() => Aiflow.Core.CliTools.CliRegistry.Current = _savedRegistry;

    // a 5-hour window half gone: elapsed 0.5, target 50
    private static JsonObject Half(double used, bool limited = false, int warn = 90) =>
        LimitStates.Window("five_hour", new LimitWindowData("five_hour", used, Now.AddHours(2.5), limited), Now, warn);

    private static DateTimeOffset? At(JsonNode? node) => Time.ParseIso(JsonRead.AsString(node));

    [Fact]
    public void Use_behind_the_window_is_ok_with_the_target_and_no_run_out_time()
    {
        var w = Half(20);

        Assert.Equal(("ok", 50, 0.5), (JsonRead.AsString(w["state"]), (int)w["target_percent"]!, (double)w["elapsed"]!));
        Assert.Equal(Now.AddHours(-2.5), At(w["started_at"]));
        Assert.Equal(Now.AddHours(2.5), At(w["resets_at"]));
        Assert.Equal(18000, (long)w["window_seconds"]!);
        Assert.Null(w["runs_out_at"]);
    }

    [Fact]
    public void Use_ahead_of_the_window_is_pace_with_the_time_it_runs_out()
    {
        var w = Half(60);

        // 40 % left at 120 % of the window per window: 5 h × 40 / 120 = 100 min
        Assert.Equal("pace", JsonRead.AsString(w["state"]));
        Assert.Equal(Now.AddMinutes(100), At(w["runs_out_at"]));
    }

    [Fact]
    public void Use_a_little_ahead_is_still_ok_but_shows_when_it_would_run_out()
    {
        var w = Half(52); // rate 104 %, but within target + 3

        Assert.Equal("ok", JsonRead.AsString(w["state"]));
        Assert.NotNull(At(w["runs_out_at"]));
    }

    [Fact]
    public void Threshold_and_the_end_of_the_limit()
    {
        Assert.Equal("high", JsonRead.AsString(Half(92)["state"]));
        Assert.Equal("pace", JsonRead.AsString(Half(92, warn: 95)["state"]));
        Assert.Null(Half(92)["runs_out_at"]);
        Assert.Equal("out", JsonRead.AsString(Half(100)["state"]));
        Assert.Equal("out", JsonRead.AsString(Half(40, limited: true)["state"]));
    }

    [Fact]
    public void Lowest_threshold_of_80_marks_high_earlier()
    {
        Assert.Equal("high", JsonRead.AsString(Half(82, warn: 80)["state"]));
        Assert.Equal("pace", JsonRead.AsString(Half(82)["state"]));
    }

    [Fact]
    public void Window_not_started_or_past_its_reset_is_idle_and_a_missing_one_has_no_data()
    {
        var passed = LimitStates.Window("five_hour", new LimitWindowData("five_hour", 80, Now.AddMinutes(-1)), Now, 90);
        var fresh = LimitStates.Window("week", new LimitWindowData("week", 0, Now.AddDays(7), NotStarted: true), Now, 90);
        var none = LimitStates.Window("week", null, Now, 90);

        Assert.Equal(("idle", "0"), (JsonRead.AsString(passed["state"]), passed["used_percent"]!.ToJsonString()));
        Assert.Null(passed["resets_at"]);
        Assert.Equal("idle", JsonRead.AsString(fresh["state"]));
        Assert.Equal("no_data", JsonRead.AsString(none["state"]));
        Assert.Null(none["used_percent"]);
    }

    [Fact]
    public void Month_is_the_billing_month_that_ends_at_the_reset()
    {
        Assert.Equal(TimeSpan.FromDays(28), LimitStates.Length("month", new DateTimeOffset(2026, 3, 15, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(TimeSpan.FromDays(7), LimitStates.Length("week", null));
    }

    [Fact]
    public void Provider_state_is_the_worst_window_and_none_without_windows()
    {
        var p = new ProviderData("claude", "Claude", null, "claude_code", "ok", null, Now,
            [new LimitWindowData("five_hour", 10, Now.AddHours(2.5)), new LimitWindowData("week", 93, Now.AddDays(1))]);
        var empty = new ProviderData("claude", "Claude", null, "claude_code", "no_data", LimitReasons.NoSnapshot, null, []);
        var noKey = new ProviderData("opencode", "opencode Go", null, "opencode_go", "no_key", LimitReasons.NoKey, null, []);

        var limits = LimitStates.Limits([p, empty], Now, 90);
        var providers = (JsonArray)limits["providers"]!;

        Assert.Equal(90, (int)limits["warn_percent"]!);
        Assert.Equal("high", JsonRead.AsString(providers[0]!["state"]));
        Assert.Equal(["five_hour", "week"], ((JsonArray)providers[0]!["windows"]!).Select(w => JsonRead.AsString(w!["id"])));
        Assert.Null(providers[1]!["state"]);
        Assert.NotNull(JsonRead.AsString(providers[1]!["note"]));
        Assert.Equal(3, ((JsonArray)LimitStates.Provider(noKey, Now, 90)["windows"]!).Count);
    }

    [Theory]
    [InlineData(LimitReasons.NoSnapshot)]
    [InlineData(LimitReasons.NoSubscription)]
    [InlineData(LimitReasons.NoKey)]
    [InlineData(LimitReasons.Unauthorized)]
    [InlineData(LimitReasons.NotCovered)]
    [InlineData(LimitReasons.NoLogin)]
    [InlineData(LimitReasons.NoLimits)]
    [InlineData(LimitReasons.Unavailable)]
    [InlineData(LimitReasons.Network)]
    [InlineData(LimitReasons.BadResponse)]
    [InlineData(LimitReasons.RateLimited)]
    public void Generic_reason_note_fallback_covers_all_reason_codes_when_plugin_omits_note(string reason)
    {
        var data = new ProviderData("custom", "Custom", null, "custom_sub", "no_data", reason, null, [], Note: null);
        var json = LimitStates.Provider(data, Now, 90);
        var note = JsonRead.AsString(json["note"]);
        Assert.False(string.IsNullOrWhiteSpace(note));
    }
}

/// <summary>The settings of the whole machine and the opencode key file.</summary>
public sealed class GlobalSettingsTests : ServiceCase
{
    [Fact]
    public void Defaults_without_a_file_and_for_invalid_values()
    {
        Assert.Equal(new GlobalSettings.Values("panel", true, 90, true, "pause", true), GlobalSettings.Read());

        AiflowJson.Write(GlobalSettings.ConfigPath(), new JsonObject
        {
            ["session_open"] = "window",
            ["limits_warn_percent"] = 85,
            ["console_keep_tabs"] = "yes",
            ["desktop_notify"] = false,
        });

        Assert.Equal(new GlobalSettings.Values("panel", true, 90, true, "pause", false), GlobalSettings.Read());
    }

    [Fact]
    public void Set_checks_the_value_and_keeps_the_other_keys()
    {
        AiflowJson.Write(GlobalSettings.ConfigPath(), new JsonObject { ["projects"] = new JsonArray("x") });

        Assert.NotNull(GlobalSettings.Set(GlobalSettings.LimitsWarnPercent, 85));
        Assert.NotNull(GlobalSettings.Set(GlobalSettings.LimitsWarnPercent, "90"));
        Assert.NotNull(GlobalSettings.Set(GlobalSettings.SessionOpen, "window"));
        Assert.NotNull(GlobalSettings.Set(GlobalSettings.LimitsOnExhausted, "stop"));
        Assert.NotNull(GlobalSettings.Set(GlobalSettings.LimitsPaceNotify, "true"));
        Assert.NotNull(GlobalSettings.Set("desktop_notify", false));
        Assert.Null(GlobalSettings.Set(GlobalSettings.LimitsWarnPercent, 95.0));
        Assert.Null(GlobalSettings.Set(GlobalSettings.SessionOpen, "terminal"));
        Assert.Null(GlobalSettings.Set(GlobalSettings.ConsoleKeepTabs, false));
        Assert.Null(GlobalSettings.Set(GlobalSettings.LimitsPaceNotify, false));
        Assert.Null(GlobalSettings.Set(GlobalSettings.LimitsOnExhausted, "ask"));
        Assert.NotNull(GlobalSettings.Set(GlobalSettings.ClaudeUsagePoll, "off"));
        Assert.True(GlobalSettings.Read().ClaudeUsagePoll); // absent: on

        Assert.Equal(new GlobalSettings.Values("terminal", false, 95, false, "ask", true), GlobalSettings.Read());
        Assert.Null(GlobalSettings.Set(GlobalSettings.ClaudeUsagePoll, false));
        Assert.False(GlobalSettings.Read().ClaudeUsagePoll);
        Assert.Null(GlobalSettings.Set(GlobalSettings.ClaudeUsagePoll, true));
        Assert.Equal(
            """{"projects": ["x"], "limits_warn_percent": 95, "session_open": "terminal", "console_keep_tabs": false, "limits_pace_notify": false, "limits_on_exhausted": "ask", "claude_usage_poll": true}""",
            AiflowJson.Line(AiflowJson.Read(GlobalSettings.ConfigPath())));
    }

    [Fact]
    public void Set_leaves_a_damaged_config_as_it_is()
    {
        File.WriteAllText(GlobalSettings.ConfigPath(), "{\"projects\": [");

        Assert.NotNull(GlobalSettings.Set(GlobalSettings.SessionOpen, "terminal"));
        Assert.Equal("{\"projects\": [", File.ReadAllText(GlobalSettings.ConfigPath()));
    }

    [Fact]
    public void Key_lives_in_its_own_file_and_an_empty_key_deletes_it()
    {
        Assert.False(GlobalSettings.KeySet());

        GlobalSettings.WriteKey("  sk-secret\n");

        Assert.Equal("sk-secret", GlobalSettings.ReadKey());
        Assert.Equal(Path.Combine(Home, "opencode-go.key"), GlobalSettings.KeyPath());
        Assert.False(File.Exists(GlobalSettings.ConfigPath()));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(GlobalSettings.KeyPath()));
        }

        GlobalSettings.WriteKey(string.Empty);

        Assert.False(File.Exists(GlobalSettings.KeyPath()));
        Assert.Null(GlobalSettings.ReadKey());
    }
}
