using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service.Limits;

namespace Aiflow.Service.Tests;

/// <summary>
/// The Antigravity CLI windows in the monitor: a fake <c>agy usage --json</c> and <c>agy login --status</c> answer, no
/// <c>agy</c> runs. Both quota groups, exit classification, cadence, account hashing, and independent holds.
/// </summary>
public sealed class AntigravityLimitsTests : ServiceCase
{
    private readonly List<string[]> _usageCalls = [];
    private readonly List<string[]> _loginCalls = [];
    private readonly List<string> _hurried = [];
    private readonly List<Action> _deferred = [];
    private bool _found = true;
    private bool _defer;
    private Func<ProcessResult> _usage;
    private Func<ProcessResult> _login;

    public AntigravityLimitsTests()
    {
        _usage = () => UsageJson(
            Group("Gemini Models", Bucket("gemini-5h", "5h", 0.8, Clock.Now.AddHours(3)), Bucket("gemini-weekly", "weekly", 0.6, Clock.Now.AddDays(2))),
            Group("Claude and GPT models", Bucket("3p-5h", "5h", 0.9, Clock.Now.AddHours(4)), Bucket("3p-weekly", "weekly", 0.5, Clock.Now.AddDays(2))));
        _login = () => Printed("Signed in as alice@example.test (Google OAuth).");
        Assert.Null(GlobalSettings.Set(GlobalSettings.ClaudeUsagePoll, false));
        Enable(true);
    }

    private static void Enable(bool on)
    {
        var config = AiflowJson.Read(GlobalSettings.ConfigPath()) as JsonObject ?? [];
        config["tools"] = new JsonObject { ["antigravity"] = new JsonObject { ["enabled"] = on } };
        AiflowJson.Write(GlobalSettings.ConfigPath(), config);
    }

    private LimitsMonitor Monitor() => new(
        Seams with
        {
            Which = name => _found && name == "agy" ? "/opt/agy" : null,
            Run = (cmd, cwd, seconds, _) =>
            {
                Assert.Equal(Home, cwd);
                if (cmd is [_, "usage", "--json"])
                {
                    Assert.Equal(AntigravityUsage.TimeoutSeconds, seconds);
                    _usageCalls.Add([.. cmd]);
                    return _usage();
                }

                if (cmd is [_, "login", "--status"])
                {
                    Assert.Equal(AntigravityUsage.LoginTimeoutSeconds, seconds);
                    _loginCalls.Add([.. cmd]);
                    return _login();
                }

                throw new InvalidOperationException($"unexpected command: {string.Join(' ', cmd)}");
            },
        }, Home, () => [Root], _hurried.Add, () => null, work =>
        {
            if (_defer)
            {
                _deferred.Add(work);
            }
            else
            {
                work();
            }
        }, LogText.WriteLine);

    private static ProcessResult Printed(string text) => new([], 0, text + "\n", string.Empty);

    private static ProcessResult Failed(string stderr, string stdout = "") => new([], 1, stdout, stderr);

    private static JsonObject Bucket(string id, string window, double remaining, DateTimeOffset? reset)
    {
        var b = new JsonObject { ["id"] = id, ["window"] = window, ["remaining_fraction"] = remaining };
        if (reset is { } at)
        {
            b["reset_time"] = Time.Iso(at);
        }

        return b;
    }

    private static JsonObject Group(string name, params JsonObject[] buckets) =>
        new() { ["name"] = name, ["buckets"] = new JsonArray([.. buckets]) };

    private static ProcessResult UsageJson(params JsonObject[] groups) => Printed(AiflowJson.Line(new JsonObject
    {
        ["status"] = "SUCCESS",
        ["command"] = new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["groups"] = new JsonArray([.. groups]),
            },
        },
    }));

    private static JsonObject? Provider(JsonNode? limits, string id) =>
        ((JsonArray)limits!["providers"]!).OfType<JsonObject>().SingleOrDefault(p => JsonRead.AsString(p["id"]) == id);

    private static (string? Status, string? Reason) Status(LimitsMonitor monitor, string id = "antigravity")
    {
        var p = Provider(monitor.Limits(), id)!;
        return (JsonRead.AsString(p["status"]), JsonRead.AsString(p["reason"]));
    }

    private static string Windows(LimitsMonitor monitor, string id = "antigravity") => string.Join(" ",
        ((JsonArray)Provider(monitor.Limits(), id)!["windows"]!)
            .Select(w => $"{w!["id"]}={w["state"]}:{w["used_percent"]?.ToString() ?? "-"}"));

    private static string Held() => string.Join(" ", LimitHolds.Read().Select(h => h.Key).Order(StringComparer.Ordinal));

    private void Round(LimitsMonitor monitor)
    {
        Clock.Now += LimitsMonitor.FetchEvery;
        monitor.Tick();
    }

    [Fact]
    public void Both_quota_groups_are_parsed_with_used_percent_and_hashed_accounts()
    {
        var monitor = Monitor();
        Assert.Null(Provider(monitor.Limits(), "antigravity"));
        Assert.Null(Provider(monitor.Limits(), "antigravity_3p"));

        monitor.Tick();

        Assert.Equal(["/opt/agy", "usage", "--json"], Assert.Single(_usageCalls));
        Assert.Equal(["/opt/agy", "login", "--status"], Assert.Single(_loginCalls));

        var limits = monitor.Limits();
        var gemini = Provider(limits, "antigravity")!;
        var thirdParty = Provider(limits, "antigravity_3p")!;
        Assert.Equal(("Antigravity (Gemini)", "antigravity_cli", "ok", Time.Iso(Clock.Now)),
            ((string)gemini["name"]!, (string)gemini["source"]!, (string)gemini["status"]!, (string)gemini["fetched_at"]!));
        Assert.Equal(("Antigravity (Claude/GPT)", "antigravity_cli", "ok", Time.Iso(Clock.Now)),
            ((string)thirdParty["name"]!, (string)thirdParty["source"]!, (string)thirdParty["status"]!, (string)thirdParty["fetched_at"]!));
        Assert.Null(gemini["plan"]);
        Assert.Null(gemini["note"]);
        Assert.Null(thirdParty["note"]);
        Assert.Equal("five_hour=ok:20 week=ok:40", Windows(monitor, "antigravity"));
        Assert.Equal("five_hour=ok:10 week=ok:50", Windows(monitor, "antigravity_3p"));

        Assert.Equal(SubscriptionAccount.Of("antigravity", "alice@example.test"), JsonRead.AsString(gemini["account"]));
        Assert.Equal(SubscriptionAccount.Of("antigravity_3p", "alice@example.test"), JsonRead.AsString(thirdParty["account"]));
        Assert.NotEqual(JsonRead.AsString(gemini["account"]), JsonRead.AsString(thirdParty["account"]));
        Assert.DoesNotContain("alice@example.test", AiflowJson.Line(limits) + LogText, StringComparison.Ordinal);
    }

    [Fact]
    public void Unstarted_buckets_with_omitted_or_epoch_reset_time_are_idle()
    {
        _usage = () => UsageJson(
            Group("Gemini Models",
                Bucket("gemini-5h", "5h", 1.0, null),
                Bucket("gemini-weekly", "weekly", 1.0, DateTimeOffset.UnixEpoch)));
        var monitor = Monitor();

        monitor.Tick();

        Assert.Equal("five_hour=idle:0 week=idle:0", Windows(monitor));
        Assert.Null(Provider(monitor.Limits(), "antigravity_3p"));
    }

    [Theory]
    [InlineData("Signed in as bob@example.test (Google OAuth).", "bob@example.test")]
    [InlineData("Signed in as bob@example.test.", "bob@example.test")]
    [InlineData("Signed in.", null)]
    [InlineData("Using Gemini API key.", null)]
    public void Login_status_identity_is_parsed_cleanly(string stdout, string? expected) =>
        Assert.Equal(expected, AntigravityUsage.ParseIdentity(stdout));

    [Fact]
    public void Read_is_every_five_minutes_and_on_a_refresh_and_never_twice_at_once()
    {
        var monitor = Monitor();
        monitor.Tick();
        Clock.Now += TimeSpan.FromMinutes(4);
        monitor.Tick();
        monitor.Limits();
        Assert.Single(_usageCalls);
        monitor.Refresh();
        Assert.Equal(2, _usageCalls.Count);

        _defer = true;
        Round(monitor);
        Round(monitor);
        monitor.Refresh();
        Assert.Equal(2, _usageCalls.Count);
        Assert.Single(_deferred)();
        Assert.Equal(3, _usageCalls.Count);
        monitor.Refresh();
        Assert.Equal(4, _usageCalls.Count);
    }

    [Fact]
    public void Disabled_or_missing_antigravity_is_not_polled_and_clears_both_rows()
    {
        Enable(false);
        var monitor = Monitor();
        monitor.Tick();
        monitor.Refresh();
        Enable(true);
        _found = false;
        monitor.Tick();
        Assert.Empty(_usageCalls);
        Assert.Null(Provider(monitor.Limits(), "antigravity"));
        Assert.Null(Provider(monitor.Limits(), "antigravity_3p"));

        _found = true;
        monitor.Tick();
        Assert.NotNull(Provider(monitor.Limits(), "antigravity"));
        Assert.NotNull(Provider(monitor.Limits(), "antigravity_3p"));

        _defer = true;
        Round(monitor);
        Enable(false);
        monitor.Tick();
        Assert.Single(_deferred)();
        Assert.Null(Provider(monitor.Limits(), "antigravity"));
        Assert.Null(Provider(monitor.Limits(), "antigravity_3p"));
    }

    [Fact]
    public void Antigravity_is_off_until_the_user_enables_it()
    {
        AiflowJson.Write(GlobalSettings.ConfigPath(), new JsonObject());
        Monitor().Tick();
        Assert.Empty(_usageCalls);
    }

    [Theory]
    [InlineData("Error: not signed in, please run agy login", "no_login", "agy login")]
    [InlineData("Error: usage is not available with a Gemini API key", "no_limits", "нет квот подписки")]
    [InlineData("Error: no quota summary is available for Application Default Credentials", "no_limits", "нет квот подписки")]
    [InlineData("Error: unknown command \"usage\" for \"agy\"", "unavailable", "agy usage")]
    public void Non_zero_exit_reasons_have_localized_antigravity_notes(string stderr, string reason, string note)
    {
        _usage = () => Failed(stderr);
        var monitor = Monitor();

        monitor.Tick();

        Assert.Equal(("no_data", reason), Status(monitor));
        Assert.Contains(note, (string)Provider(monitor.Limits(), "antigravity")!["note"]!, StringComparison.Ordinal);
        Assert.Null(Provider(monitor.Limits(), "antigravity_3p"));
    }

    [Fact]
    public void Empty_groups_report_no_limits_and_drop_both_holds()
    {
        Assert.Null(GlobalSettings.SetApproval("antigravity", "week", 40));
        Assert.Null(GlobalSettings.SetApproval("antigravity_3p", "week", 50));
        var monitor = Monitor();
        monitor.Tick();
        Assert.Equal("antigravity antigravity_3p", Held());
        _hurried.Clear();

        _usage = () => UsageJson();
        monitor.Refresh();

        Assert.Equal(("no_data", "no_limits"), Status(monitor));
        Assert.Null(Provider(monitor.Limits(), "antigravity_3p"));
        Assert.Equal(string.Empty, Held());
        Assert.NotEmpty(_hurried);
    }

    [Fact]
    public void Gemini_only_response_omits_third_party_and_drops_only_third_party_hold()
    {
        Assert.Null(GlobalSettings.SetApproval("antigravity", "week", 40));
        Assert.Null(GlobalSettings.SetApproval("antigravity_3p", "week", 50));
        var monitor = Monitor();
        monitor.Tick();
        Assert.Equal("antigravity antigravity_3p", Held());
        _hurried.Clear();

        _usage = () => UsageJson(Group("Gemini Models",
            Bucket("gemini-5h", "5h", 0.8, Clock.Now.AddHours(3)),
            Bucket("gemini-weekly", "weekly", 0.6, Clock.Now.AddDays(2))));
        monitor.Refresh();

        Assert.NotNull(Provider(monitor.Limits(), "antigravity"));
        Assert.Null(Provider(monitor.Limits(), "antigravity_3p"));
        Assert.Equal("antigravity", Held());
        Assert.Equal([Root], _hurried);
    }

    [Fact]
    public void Transient_failure_keeps_both_groups_and_logs_cause_once()
    {
        var monitor = Monitor();
        monitor.Tick();
        var at = Time.Iso(Clock.Now);

        _usage = () => Failed("dial tcp: i/o timeout");
        Round(monitor);
        Round(monitor);

        Assert.Equal(("error", "network"), Status(monitor, "antigravity"));
        Assert.Equal(("error", "network"), Status(monitor, "antigravity_3p"));
        Assert.Equal("five_hour=ok:20 week=ok:40", Windows(monitor, "antigravity"));
        Assert.Equal("five_hour=ok:10 week=ok:50", Windows(monitor, "antigravity_3p"));
        Assert.Equal(at, (string)Provider(monitor.Limits(), "antigravity")!["fetched_at"]!);
        Assert.Single(LogText.ToString().Split('\n'), l => l.Contains("dial tcp: i/o timeout", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"status": "ERROR", "command": {"data": {"groups": []}}}""")]
    [InlineData("""{"status": "SUCCESS", "command": {"data": {"groups": [{"name": "Gemini Models", "buckets": [{"id": "gemini-5h", "window": "5h", "remaining_fraction": 0.5}]}]}}}""")]
    [InlineData("""{"status": "SUCCESS", "command": {"data": {"groups": [{"name": "Gemini Models", "buckets": [{"id": "gemini-5h", "window": "5h", "remaining_fraction": 0.5, "reset_time": "1970-01-01T00:00:00Z"}]}]}}}""")]
    public void Malformed_or_missing_reset_response_keeps_previous_windows(string text)
    {
        var monitor = Monitor();
        monitor.Tick();
        _usage = () => Printed(text);

        Round(monitor);

        Assert.Equal(("error", "bad_response"), Status(monitor, "antigravity"));
        Assert.Equal(("error", "bad_response"), Status(monitor, "antigravity_3p"));
        Assert.Equal("five_hour=ok:20 week=ok:40", Windows(monitor, "antigravity"));
        Assert.Equal("five_hour=ok:10 week=ok:50", Windows(monitor, "antigravity_3p"));
    }

    [Fact]
    public void Holds_for_gemini_and_third_party_are_independent()
    {
        Assert.Null(GlobalSettings.SetApproval("antigravity", "week", 40));
        Assert.Null(GlobalSettings.SetApproval("antigravity_3p", "week", 50));
        var told = _usage();
        _usage = () => told;
        var monitor = Monitor();
        monitor.Tick();
        Assert.Equal("antigravity antigravity_3p", Held());

        monitor.Allow("antigravity", ["week"]);
        Round(monitor);
        Assert.Equal("antigravity_3p", Held());

        monitor.Allow("antigravity_3p", ["week"]);
        Round(monitor);
        Assert.Equal(string.Empty, Held());
    }
}
