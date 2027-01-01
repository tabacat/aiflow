using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using Aiflow.Service.Plugins;
using Aiflow.Testing;

namespace Aiflow.Service.Tests;

/// <summary>What a plugin decides in place of the user: plans, protected paths, the way to the merge, the rules of the project.</summary>
public sealed class PluginDecisionsTests : PluginQueueCase
{
    private static readonly Actor Acme = new("acme", "Acme Board");

    private JsonNode? Call(string method, JsonObject? args = null)
    {
        args ??= [];
        args.TryAdd("project", First.Id);
        return new PluginDecisions(Access, Seams).Answer(method, args, Acme);
    }

    private string Refused(string method, JsonObject args, string code = PluginCallException.Failed)
    {
        var error = Assert.Throws<PluginCallException>(() => Call(method, args));
        Assert.Equal(code, error.Code);
        return error.Message;
    }

    /// <summary>The one entry of the history and the one line of the journal, both of the plugin, both with this text.</summary>
    private void Recorded(string text, string id = "a")
    {
        var entry = Assert.Single(Entries(id), ByPlugin);
        var line = Assert.Single(LoggedEvents(), ByPlugin);
        Assert.All([entry, line], x => Assert.Equal("plugin:acme", (string?)x["by"]));
        Assert.Equal($"the plugin Acme Board {text}", (string?)entry["note"]);
        Assert.Equal($"{id}: the plugin Acme Board {text}", (string?)line["text"]);
        Assert.False(entry.ContainsKey(TaskHistory.Seq)); // no transition: no event for the plugins
        Assert.Equal((string?)entry["from"], (string?)entry["to"]);
    }

    private static bool ByPlugin(JsonObject x) => JsonRead.Str(x["by"]).StartsWith("plugin:", StringComparison.Ordinal);

    private IEnumerable<JsonObject> Entries(string id) => (Store.Task(id)!["history"] as JsonArray ?? []).OfType<JsonObject>();

    private void NothingRecorded() => Assert.DoesNotContain(LoggedEvents(), ByPlugin);

    private FileLock Pass()
    {
        var pass = new FileLock(Path.Combine(Store.Runs, "tick.lock"), staleMinutes: 15);
        Assert.True(pass.Acquire(1));
        return pass;
    }

    private static string[] Ids(JsonNode? list) => [.. list!.AsArray().Select(x => (string)x!["task"]!)];

    // -- plans

    private void Plan(string id = "a", int pr = 7, string body = FakeGh.Plan, JsonObject? extra = null)
    {
        Gh.AddPr(pr, id, body);
        Add(id, new JsonObject { ["state"] = "plan_review", ["pr"] = pr, ["plan_at"] = "v1" });
        Patch(id, extra ?? []);
    }

    private static JsonObject Version(string version, string id = "a") => new() { ["task"] = id, ["version"] = version };

    [Fact]
    public void Only_plans_that_wait_for_the_user_are_listed()
    {
        Plan();
        Plan("auto", 8, extra: new JsonObject { ["auto_approve"] = new JsonObject { ["by"] = "cli" } });
        Plan("approved", 9, extra: new JsonObject { ["plan_approved"] = true });
        Plan("working", 10, extra: new JsonObject { ["state"] = "in_progress" });
        Plan("direct", 11, extra: new JsonObject { ["direct"] = true });

        var plan = Assert.Single(Call("plans.approve.list")!.AsArray())!;

        Assert.Equal((First.Id, "a", 7, "v1"), ((string?)plan["project"], (string?)plan["task"], (int)plan["pull_request"]!, (string?)plan["plan_version"]));
        Assert.Empty(Ids(Call("plans.approve.list", new JsonObject { ["project"] = SecondId })));
        Assert.Equal(["a"], Ids(Call("plans.approve.list", new JsonObject { ["project"] = null }))); // every project
    }

    [Fact]
    public void A_plan_is_approved_once_with_the_label_the_mark_and_the_record()
    {
        Plan();

        Assert.False((bool)Call("plans.approve.approve", Version("v1"))!["queued"]!);
        Call("plans.approve.approve", Version("v1"));

        Assert.Equal(["plan-approved"], Gh.Labels(7));
        Assert.Single(Gh.Prs[7]["labels"]!.AsArray());
        Assert.True((bool)Store.Task("a")!["plan_approved"]!);
        Recorded("approved the plan");
    }

    [Theory]
    [InlineData("the version")]
    [InlineData("no version")]
    [InlineData("a newer report")]
    [InlineData("a question")]
    [InlineData("an amendment")]
    [InlineData("the state")]
    [InlineData("no plan")]
    public void Another_plan_or_an_unfinished_one_is_not_approved(string what)
    {
        Plan(body: what == "a question" ? FakeGh.Plan + "\n\n## Open questions\n- Blue or green?\n" : FakeGh.Plan);
        switch (what)
        {
            case "a newer report":
                Patch("a", new JsonObject { ["plan_at"] = "2026-03-01T09:00:00Z" });
                Reports.WriteReport(Root, "a", "planner", "plan_ready", 7);
                break;
            case "an amendment":
                Patch("a", new JsonObject { ["amendments"] = new JsonArray(new JsonObject { ["n"] = 1, ["at"] = "2026-03-01T10:00:00Z", ["text"] = "a gate too" }) });
                break;
            case "the state":
                Patch("a", new JsonObject { ["state"] = "in_progress" });
                break;
            case "no plan":
                Patch("a", new JsonObject { ["direct"] = true });
                break;
        }

        Refused("plans.approve.approve", Version(what switch
        {
            "the version" => "v2",
            "no version" => string.Empty,
            "a newer report" => "2026-03-01T09:00:00Z",
            _ => "v1",
        }));

        Assert.Empty(Gh.Labels(7));
        Assert.False(JsonRead.Truthy(Store.Task("a")!["plan_approved"]));
        NothingRecorded();
    }

    [Fact]
    public void An_unknown_project_and_task_are_refused()
    {
        Plan();
        Assert.Contains("acme-nowhere", Refused("plans.approve.approve", new JsonObject { ["project"] = "acme-nowhere", ["task"] = "a", ["version"] = "v1" }), StringComparison.Ordinal);
        Assert.Contains("nope", Refused("plans.approve.approve", Version("v1", "nope")), StringComparison.Ordinal);
        Assert.Contains("nope", Refused("merge.get", new JsonObject { ["task"] = "nope" }), StringComparison.Ordinal);
    }

    [Fact]
    public void While_a_pass_runs_an_approval_and_a_permission_wait_in_the_queue_with_the_plugin()
    {
        Plan();
        Patch("a", new JsonObject { ["path_request"] = new JsonArray("infra/a.yml") });
        var pass = Pass();
        try
        {
            Assert.True((bool)Call("plans.approve.approve", Version("v1"))!["queued"]!);
            Assert.True((bool)Call("paths.allow.allow", Paths("infra/a.yml"))!["queued"]!);
        }
        finally
        {
            pass.Release();
        }

        Assert.Empty(Gh.Labels(7));
        NothingRecorded();
        var commands = TakeCommands();
        Assert.Equal([("approve", "v1"), ("allow_paths", null)], commands.Select(c => ((string)c["cmd"]!, (string?)c["plan_at"])));
        Assert.All(commands, c => Assert.Equal(("plugin:acme", "Acme Board"), ((string?)c["by"], (string?)c["by_name"])));
        Assert.Equal([Root, Root], Hurried);
    }

    // -- protected paths

    private static JsonObject Paths(params string[] paths) => new() { ["task"] = "a", ["paths"] = PluginStore.Texts(paths) };

    private void Stop(string code, string from = "in_review", JsonObject? extra = null)
    {
        Gh.AddPr(7, "a");
        Add("a", new JsonObject { ["state"] = from, ["pr"] = 7 });
        Move("a", "needs_human");
        var history = Store.Task("a")!["history"]!.DeepClone();
        history.AsArray()[^1]!["code"] = code;
        Patch("a", new JsonObject { ["history"] = history });
        Patch("a", extra ?? []);
    }

    [Fact]
    public void The_paths_that_the_task_asks_for_are_given_and_the_task_goes_on_with_the_last_one()
    {
        Stop("paths", extra: new JsonObject { ["path_request"] = new JsonArray("infra/a.yml", "infra/b.yml") });
        var asked = Assert.Single(Call("paths.allow.list")!.AsArray())!;
        Assert.Equal(["infra/a.yml", "infra/b.yml"], asked["paths"]!.AsArray().Select(p => (string?)p));

        var first = Call("paths.allow.allow", Paths("infra/a.yml"))!;

        Assert.Equal((false, """["infra/a.yml"]"""), ((bool)first["queued"]!, first["added"]!.ToJsonString()));
        var task = Store.Task("a")!;
        Assert.Equal("""["infra/a.yml"]""", task["allowed_protected_paths"]!.ToJsonString());
        Assert.Equal("""["infra/b.yml"]""", task["path_request"]!.ToJsonString());
        Assert.Equal("плагин «Acme Board» разрешил защищённые пути: infra/a.yml", (string?)task["retry_note"]);
        Assert.Empty(TakeCommands()); // the rest is still asked for
        Recorded("allowed protected paths: infra/a.yml");

        Assert.Empty(Call("paths.allow.allow", Paths("infra/a.yml"))!["added"]!.AsArray()); // allowed already
        Recorded("allowed protected paths: infra/a.yml");

        Call("paths.allow.allow", Paths("infra/b.yml"));
        var retry = Assert.Single(TakeCommands());
        Assert.Equal(("retry", "paths", "plugin:acme", (string?)Store.Task("a")!["state_at"]),
            ((string?)retry["cmd"], (string?)retry["reason"], (string?)retry["by"], (string?)retry["stop_at"]));
        Assert.Empty(Call("paths.allow.list")!.AsArray());
    }

    [Theory]
    [InlineData("src/a.cs")] // not asked for
    [InlineData("infra/**")] // more than it asked for
    [InlineData("../infra/a.yml")]
    [InlineData("**")]
    [InlineData("")]
    public void One_path_that_is_not_asked_for_refuses_the_whole_call(string path)
    {
        Stop("paths", extra: new JsonObject { ["path_request"] = new JsonArray("infra/a.yml") });

        Refused("paths.allow.allow", path.Length == 0 ? Paths() : Paths("infra/a.yml", path));

        Assert.False(JsonRead.Truthy(Store.Task("a")!["allowed_protected_paths"]));
        Assert.Empty(TakeCommands());
        NothingRecorded();
    }

    [Fact]
    public void More_than_20_paths_are_refused() =>
        TooMany([.. Enumerable.Range(0, 21).Select(i => $"infra/{i}.yml")]);

    private void TooMany(string[] paths)
    {
        Stop("paths", extra: new JsonObject { ["path_request"] = PluginStore.Texts(paths) });
        Refused("paths.allow.allow", Paths(paths));
        Assert.Equal(20, Call("paths.allow.allow", Paths(paths[..20]))!["added"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("rounds")]
    [InlineData("asks")]
    public void At_another_stop_the_paths_are_given_and_the_task_waits_on(string code)
    {
        Stop(code, extra: new JsonObject { ["path_request"] = new JsonArray("infra/a.yml") });

        Call("paths.allow.allow", Paths("infra/a.yml"));

        Assert.Equal("""["infra/a.yml"]""", Store.Task("a")!["allowed_protected_paths"]!.ToJsonString());
        Assert.Empty(TakeCommands());
    }

    [Fact]
    public void A_session_at_work_learns_its_new_paths()
    {
        Add("a", new JsonObject { ["state"] = "in_progress", ["path_request"] = new JsonArray("infra/a.yml") });

        Call("paths.allow.allow", Paths("infra/a.yml"));

        Assert.Equal("paths_allowed", (string?)Assert.Single(TakeCommands())["cmd"]);
    }

    [Theory]
    [InlineData("plan_review")]
    [InlineData("plan_check")]
    [InlineData("approved")]
    public void Paths_allowed_before_worker_do_not_wake_the_planner(string state)
    {
        Add("a", new JsonObject { ["state"] = state, ["path_request"] = new JsonArray("infra/a.yml") });

        Call("paths.allow.allow", Paths("infra/a.yml"));

        var t = Store.Task("a")!;
        Assert.Equal("""["infra/a.yml"]""", t["allowed_protected_paths"]!.ToJsonString());
        Assert.False(t.ContainsKey("path_request"));
        Assert.Empty(TakeCommands());
    }

    // -- the way to the merge

    private static JsonObject Commit(string commit) => new() { ["task"] = "a", ["commit"] = commit };

    private string Status() => (string)Call("merge.get", new JsonObject { ["task"] = "a" })!["status"]!;

    [Fact]
    public void A_stopped_pull_request_is_sent_on_with_the_commit_that_the_plugin_saw()
    {
        Stop("rounds");
        var info = Call("merge.get", new JsonObject { ["task"] = "a" })!;
        Assert.Equal((7, "sha7", "stopped", "rounds"), ((int)info["pull_request"]!, (string?)info["commit"], (string?)info["status"], (string?)info["stop"]));

        Refused("merge.request", Commit("sha6"));
        Refused("merge.request", Commit(string.Empty));
        Assert.Empty(Store.PendingCommands());

        Assert.Equal("on_its_way", (string?)Call("merge.request", Commit("sha7"))!["status"]);
        Assert.Equal("on_its_way", Status()); // the queue has it
        Call("merge.request", Commit("sha7"));

        var retry = Assert.Single(TakeCommands());
        Assert.Equal(("retry", "merge", "sha7", "plugin:acme"), ((string?)retry["cmd"], (string?)retry["reason"], (string?)retry["head"], (string?)retry["by"]));
        NothingRecorded(); // the pass writes it
    }

    [Theory]
    [InlineData("ready", "on_its_way")]
    [InlineData("in_review", "on_its_way")]
    [InlineData("in_progress", "not_possible")]
    [InlineData("plan_review", "not_possible")]
    [InlineData("merged", "not_possible")]
    public void A_task_that_did_not_stop_gets_no_command(string state, string status)
    {
        Gh.AddPr(7, "a");
        Add("a", new JsonObject { ["state"] = state, ["pr"] = 7 });

        Assert.Equal(status, Status());
        if (status == "not_possible")
        {
            Assert.NotEmpty(Refused("merge.request", Commit("sha7")));
        }
        else
        {
            Call("merge.request", Commit("sha7"));
        }

        Assert.Empty(TakeCommands());
    }

    [Fact]
    public void Another_stage_a_pause_a_goal_a_closed_pr_and_the_limit_are_in_the_way()
    {
        Stop("session", from: "in_progress");
        Assert.Equal("not_possible", Status());

        Stop("ci", extra: new JsonObject { ["hold"] = true });
        Refused("merge.request", Commit("sha7"));
        Stop("ci", extra: new JsonObject { ["hold"] = null, ["goal_stop"] = new JsonObject { ["by"] = "queue" } });
        Refused("merge.request", Commit("sha7"));

        Stop("ci", extra: new JsonObject { ["goal_stop"] = null, ["plugin_retries"] = 3 });
        Refused("merge.request", Commit("sha7"), PluginCallException.Limit);

        Stop("ci", extra: new JsonObject { ["plugin_retries"] = 2 });
        Assert.Equal("stopped", Status());
        Gh.Prs[7]["state"] = "CLOSED";
        Assert.Equal("not_possible", Status());
        Refused("merge.request", Commit("sha7"));
        Assert.Empty(TakeCommands());
    }

    // -- settings

    private JsonObject Settings() => (JsonObject)Call("settings.security.get")!;

    private JsonObject Change(JsonObject changes, string[]? reset = null, string? version = null) => new()
    {
        ["version"] = version ?? (string?)Settings()["version"],
        ["changes"] = changes,
        ["reset"] = PluginStore.Texts(reset ?? []),
    };

    private JsonObject Own() => Store.UserConfig()!;

    [Theory]
    [InlineData("protected_paths", """["db/**"]""", "7")]
    [InlineData("goal_keep_paths", """["db/**"]""", "7")]
    [InlineData("goal_auto_approve", "false", "7")]
    [InlineData("plan_check", "\"advisory\"", "\"maybe\"")]
    [InlineData("review_identity", "\"bot\"", "\"maybe\"")]
    [InlineData("require_ci", "\"false\"", "\"maybe\"")]
    [InlineData("merge_wait_minutes", "30", "-1")]
    [InlineData("wait_workflows", "false", "7")]
    [InlineData("max_rounds", "4", "0")]
    [InlineData("nit_rounds", "2", "-1")]
    public void Each_setting_is_checked_and_changed_with_its_old_and_new_value_in_the_journal(string key, string good, string bad)
    {
        var before = Own().ToJsonString();
        Assert.Contains(key, Refused("settings.security.change", Change(new JsonObject { ["max_rounds"] = 9, [key] = JsonNode.Parse(bad) })), StringComparison.Ordinal);
        Assert.Equal(before, Own().ToJsonString()); // the good value of the same call is not written
        var old = Settings()["values"]![key]!.ToJsonString();

        var state = Call("settings.security.change", Change(new JsonObject { [key] = JsonNode.Parse(good) }))!;

        Assert.Equal(good, state["values"]![key]!.ToJsonString());
        Assert.Contains(key, state["own_keys"]!.AsArray().Select(k => (string?)k));
        var line = Assert.Single(LoggedEvents(), ByPlugin);
        Assert.Contains($"the plugin Acme Board changed the project settings: {key}: ", (string?)line["text"], StringComparison.Ordinal);
        Assert.Equal(old.Trim('"'), line["changes"]![key]!["old"]!.ToJsonString().Trim('"'));
        Assert.Equal(good.Trim('"'), line["changes"]![key]!["new"]!.ToJsonString().Trim('"'));
        Assert.Equal([Root], Hurried);
    }

    [Fact]
    public void A_key_outside_the_list_is_refused_also_in_a_reset()
    {
        Assert.Contains("auto_review", Refused("settings.security.change", Change(new JsonObject { ["auto_review"] = false })), StringComparison.Ordinal);
        Assert.Contains("notify", Refused("settings.security.change", Change([], ["notify"])), StringComparison.Ordinal);
        Assert.Contains("max_rounds", Refused("settings.security.change", Change(new JsonObject { ["max_rounds"] = 4 }, ["max_rounds"])), StringComparison.Ordinal);
        NothingRecorded();
    }

    [Fact]
    public void A_reset_brings_the_default_back_and_the_same_values_write_nothing()
    {
        var limit = (int)Settings()["values"]!["max_rounds"]!;
        Call("settings.security.change", Change(new JsonObject { ["max_rounds"] = limit + 1 }));
        Assert.True(Own().ContainsKey("max_rounds"));

        var written = LoggedEvents().Count;
        Call("settings.security.change", Change(new JsonObject { ["max_rounds"] = limit + 1, ["nit_rounds"] = null }));
        Call("settings.security.change", Change([], ["merge_wait_minutes"]));
        Assert.Equal(written, LoggedEvents().Count);

        Call("settings.security.change", Change([], ["max_rounds"]));
        Assert.False(Own().ContainsKey("max_rounds"));
        Assert.Equal((int)Store.DefaultsConfig()["max_rounds"]!, (int)Settings()["values"]!["max_rounds"]!);
    }

    [Fact]
    public void Settings_that_changed_since_the_read_are_not_overwritten()
    {
        var seen = (string)Settings()["version"]!;
        Store.SetConfig("notify", "all"); // another setting does not matter
        Assert.Equal(seen, (string?)Settings()["version"]);
        Store.SetConfig("max_rounds", 8);

        Refused("settings.security.change", Change(new JsonObject { ["protected_paths"] = new JsonArray() }, version: seen));

        Assert.Equal(8, (int)Settings()["values"]!["max_rounds"]!);
        NothingRecorded();
    }

    [Fact]
    public async Task Of_two_changes_at_once_one_is_refused()
    {
        var seen = (string)Settings()["version"]!;
        var calls = new[] { 6, 7 }.Select(n => Task.Run(() =>
        {
            try
            {
                Call("settings.security.change", Change(new JsonObject { ["max_rounds"] = n }, version: seen));
                return n;
            }
            catch (PluginCallException)
            {
                return 0;
            }
        }));

        var done = (await Task.WhenAll(calls)).Where(n => n > 0);

        Assert.Equal(Assert.Single(done), (int)Own()["max_rounds"]!);
    }

    [Fact]
    public void A_list_in_the_journal_shows_what_came_and_went()
    {
        Store.SetConfig("protected_paths", new JsonArray("infra/**", "db/**"));

        Call("settings.security.change", Change(new JsonObject { ["protected_paths"] = new JsonArray("db/**", "auth/**") }));

        Assert.EndsWith("protected_paths: +auth/**, −infra/**", (string?)LoggedEvents()[^1]["text"], StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_approval_goes_through_the_queue_and_only_where_it_can_be()
    {
        Add("a");
        JsonObject Turn(bool on, string id = "a") => new() { ["task"] = id, ["on"] = on };
        Call("settings.security.auto_approval", Turn(false)); // it is off
        Assert.Empty(Store.PendingCommands());

        Call("settings.security.auto_approval", Turn(true));
        Call("settings.security.auto_approval", Turn(false)); // not applied yet, but the last word counts

        var commands = TakeCommands();
        Assert.Equal([true, false], commands.Select(c => (bool)c["on"]!));
        Assert.All(commands, c => Assert.Equal(("auto_approve", "plugin:acme"), ((string?)c["cmd"], (string?)c["by"])));

        Add("done", new JsonObject { ["state"] = "done" });
        Refused("settings.security.auto_approval", Turn(true, "done"));
        Assert.Empty(TakeCommands());
    }

    [Theory]
    [InlineData("plans.approve.approve")]
    [InlineData("paths.allow.allow")]
    [InlineData("settings.security.auto_approval")]
    public void A_run_of_a_plugin_agent_takes_no_decision(string method)
    {
        Add("a", new JsonObject { ["state"] = TaskStates.AgentWorking });
        Patch("a", new JsonObject { ["kind"] = TaskStates.AgentKind });

        var why = Refused(method, new JsonObject { ["task"] = "a", ["version"] = "v1", ["paths"] = new JsonArray("infra/a.yml"), ["on"] = true });

        Assert.EndsWith(TaskStates.WhyNotForAgent(Store.Task("a"))!, why, StringComparison.Ordinal);
        Assert.Empty(TakeCommands());
        NothingRecorded();
    }

    [Fact]
    public void An_unknown_call_is_refused() =>
        Assert.Throws<PluginCallException>(() => Call("merge.now", new JsonObject { ["task"] = "a" }));
}
