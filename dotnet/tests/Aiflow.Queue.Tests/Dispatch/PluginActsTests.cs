using System.Text.Json.Nodes;
using P = Aiflow.Queue.Prompts.Prompts;

namespace Aiflow.Queue.Tests.Dispatch;

/// <summary>The commands of a plugin in a queue pass: each check is made again, and what is done has the plugin as its author.</summary>
public sealed class PluginActsTests : ProjectCase
{
    private static readonly Actor Acme = new("acme", "Acme Board");

    /// <summary>The stops from which only a person, or another right, leads on.</summary>
    private static readonly string[] OnlyUser =
    [
        "asks", "paths", "denied", "label", "closed", "report", "deps", "goal_rounds", "other",
        "agent_before", "agent_check", "agent_result", "agent_server", "agent_timeout", "agent_files",
    ];

    private void Command(string cmd, JsonObject? fields = null, bool plugin = true)
    {
        var c = new JsonObject { ["cmd"] = cmd, ["id"] = "a" };
        foreach (var (key, value) in fields ?? [])
        {
            c[key] = value?.DeepClone();
        }

        Store.Command(plugin ? Acme.Sign(c) : c);
    }

    private static List<JsonObject> OfPlugin(JsonNode? list) => [.. (list as JsonArray ?? []).OfType<JsonObject>().Where(x => Actor.Of(x) is not null)];

    private List<JsonObject> Journal() => OfPlugin(new JsonArray([.. Store.Events().Select(e => e!.DeepClone())]));

    private void Recorded(string text)
    {
        var entry = Assert.Single(OfPlugin(Task("a")["history"]));
        var line = Assert.Single(Journal());
        Assert.Equal(("plugin:acme", $"плагин «Acme Board» {text}"), ((string?)entry["by"], (string?)entry["note"]));
        Assert.Equal(("plugin:acme", $"a: плагин «Acme Board» {text}"), ((string?)line["by"], (string?)line["text"]));
        Assert.False(entry.ContainsKey(TaskHistory.Seq));
    }

    /// <summary>The task did not change, the journal says why, and nobody is called.</summary>
    private void Refused(string why)
    {
        Assert.Empty(OfPlugin(Task("a")["history"]));
        var line = Assert.Single(Journal());
        Assert.Equal("config", (string?)line["kind"]);
        Assert.Contains(why, (string?)line["text"], StringComparison.Ordinal);
    }

    // -- plans

    private bool Approved => Gh.Labels(7).Contains("plan-approved");

    [Fact]
    public void A_queued_approval_is_applied_to_the_plan_that_it_names()
    {
        ToPlanReview("a", 7);

        Command("approve", new JsonObject { ["plan_at"] = "2026-01-01T00:00:00Z" });
        Tick();
        Assert.False(Approved);
        Refused("не одобрил план");

        File.Delete(Path.Combine(Store.Runs, "events.jsonl"));
        var planAt = Task("a")["plan_at"]!;
        Command("approve", new JsonObject { ["plan_at"] = planAt.DeepClone() });
        Command("approve", new JsonObject { ["plan_at"] = planAt.DeepClone() });
        Tick();

        Assert.True(Approved);
        Recorded("одобрил план");
    }

    [Fact]
    public void An_approval_of_the_user_names_nobody()
    {
        ToPlanReview("a", 7);
        Command("approve", new JsonObject { ["plan_at"] = Task("a")["plan_at"]!.DeepClone() }, plugin: false);
        Tick();

        Assert.True(Approved);
        Assert.Empty(OfPlugin(Task("a")["history"]));
        Assert.Empty(Journal());
    }

    // -- a task that stopped

    private string Stop(string code, string from = "in_review", JsonObject? extra = null)
    {
        ToReady("a", 1);
        Patch("a", new JsonObject
        {
            ["state"] = "needs_human",
            ["state_at"] = Ago(1),
            ["human_reason"] = "stop",
            ["history"] = new JsonArray(new JsonObject { ["at"] = Ago(1), ["from"] = from, ["to"] = "needs_human", ["code"] = code, ["seq"] = 5 }),
        });
        Patch("a", extra ?? []);
        return (string)Task("a")["state_at"]!;
    }

    private void Merge(string stopAt, string head = "sha1") =>
        Command("retry", new JsonObject { ["stop_at"] = stopAt, ["head"] = head, ["reason"] = "merge" });

    public static TheoryData<string> Codes => [.. HumanCodes.Codes.Select(c => c.Key)];

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_stop_is_either_for_a_merge_request_or_for_the_user(string code)
    {
        Assert.NotEqual(HumanCodes.MergeRetries.Contains(code), OnlyUser.Contains(code)); // a new code must be put into one
        var stop = Stop(code, extra: new JsonObject { ["goal_retries"] = 2 });

        Merge(stop);
        Tick();

        if (OnlyUser.Contains(code))
        {
            Assert.Equal("needs_human", State("a"));
            Refused("не продолжил задачу");
            return;
        }

        Assert.NotEqual("needs_human", State("a"));
        Recorded("отправил PR дальше к мержу");
        Assert.Equal((1, 2), ((int)Task("a")["plugin_retries"]!, (int)Task("a")["goal_retries"]!));
    }

    [Fact]
    public void The_lists_have_no_unknown_stop() => Assert.Empty(HumanCodes.MergeRetries.Concat(OnlyUser).Except(HumanCodes.Codes.Select(c => c.Key)));

    [Theory]
    [InlineData("a new commit", "другой коммит")]
    [InlineData("a closed pr", "закрыт")]
    [InlineData("another stop", "не ждёт")]
    [InlineData("another stage", "не на ревью")]
    [InlineData("a pause", "на паузе")]
    [InlineData("a goal", "цели")]
    [InlineData("the limit", "3 раза")]
    [InlineData("another reason", "не ждёт")]
    public void What_changed_before_the_pass_refuses_the_request(string what, string why)
    {
        var stop = Stop("rounds", what == "another stage" ? "in_progress" : "in_review", what switch
        {
            "a pause" => new JsonObject { ["hold"] = true },
            "a goal" => new JsonObject { ["goal_stop"] = new JsonObject { ["at"] = Ago(0), ["code"] = "rounds", ["by"] = "goal" }, ["goal"] = "g" },
            "the limit" => new JsonObject { ["plugin_retries"] = 3 },
            _ => [],
        });
        if (what == "a closed pr")
        {
            Gh.Prs[1]["state"] = "CLOSED";
        }

        if (what == "another reason")
        {
            Command("retry", new JsonObject { ["stop_at"] = stop, ["head"] = "sha1", ["reason"] = "acme" });
        }
        else
        {
            Merge(what == "another stop" ? Ago(9) : stop, what == "a new commit" ? "sha0" : "sha1");
        }

        NewDispatcher().Tick();

        Assert.Equal(what == "the limit" ? 3 : null, (int?)Task("a")["plugin_retries"]);
        Refused(why);
    }

    [Theory]
    [InlineData("the button")]
    [InlineData("the label")]
    [InlineData("a path")]
    public void The_users_own_retry_gives_the_plugins_their_requests_back(string how)
    {
        Stop("rounds", extra: new JsonObject { ["plugin_retries"] = 3, ["goal_retries"] = 1, ["path_request"] = new JsonArray("infra/a.yml", "infra/b.yml") });
        switch (how)
        {
            case "the button":
                Command("retry", plugin: false);
                break;
            case "the label":
                Gh.AddLabel(1, "retry");
                break;
            default:
                Command("allow_paths", new JsonObject { ["paths"] = new JsonArray("infra/a.yml") }, plugin: false);
                break;
        }

        Tick();

        Assert.NotEqual("needs_human", State("a")); // also with a path that the user did not allow
        Assert.Null(Task("a")["plugin_retries"]);
        Assert.Null(Task("a")["goal_retries"]);
        Assert.Empty(Journal());
    }

    [Fact]
    public void A_request_during_a_pause_of_the_queue_waits_in_the_queue()
    {
        var stop = Stop("merge");
        Store.Command(new JsonObject { ["cmd"] = "pause" });
        Merge(stop);
        Tick();
        Tick();

        Assert.DoesNotContain(State("a"), new[] { "merged", "done", "in_progress" });
        Assert.Empty(Spawned);
        Recorded("отправил PR дальше к мержу");
    }

    // -- protected paths

    private void Allow(string? stopAt, params string[] paths) =>
        Command("allow_paths", new JsonObject { ["paths"] = new JsonArray([.. paths.Select(p => (JsonNode)p)]), ["stop_at"] = stopAt });

    [Fact]
    public void A_queued_permission_sends_the_task_on_when_it_has_all_paths()
    {
        var stop = Stop("paths", "in_progress", new JsonObject { ["path_request"] = new JsonArray("infra/a.yml", "infra/b.yml"), ["plugin_retries"] = 1, ["goal_retries"] = 2 });

        Allow(stop, "infra/a.yml");
        Tick();
        Assert.Equal("needs_human", State("a"));
        Assert.Equal("""["infra/b.yml"]""", Task("a")["path_request"]!.ToJsonString());
        Recorded("разрешил защищённые пути: infra/a.yml");

        Allow(stop, "infra/b.yml");
        Tick();
        Assert.NotEqual("needs_human", State("a"));
        Assert.Equal((1, 2), ((int)Task("a")["plugin_retries"]!, (int)Task("a")["goal_retries"]!));
        Assert.Contains("плагин «Acme Board» разрешил защищённые пути: infra/a.yml, infra/b.yml", LastResumed, StringComparison.Ordinal);
        Assert.DoesNotContain("человек разрешил", LastResumed, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("paths", true)]
    [InlineData("rounds", false)]
    [InlineData("asks", false)]
    public void The_retry_after_a_permission_is_only_for_the_stop_for_paths(string code, bool goesOn)
    {
        var stop = Stop(code, extra: new JsonObject { ["path_request"] = new JsonArray("infra/a.yml") });

        Allow(stop, "infra/a.yml");
        Command("retry", new JsonObject { ["stop_at"] = stop, ["reason"] = "paths" });
        Tick();

        Assert.Equal(goesOn, State("a") != "needs_human");
        Assert.Equal("""["infra/a.yml"]""", Task("a")["allowed_protected_paths"]!.ToJsonString());
    }

    [Fact]
    public void A_queued_permission_for_a_path_that_is_not_asked_for_any_more_is_refused()
    {
        var stop = Stop("paths");
        Allow(stop, "infra/a.yml");
        Tick();

        Assert.False(JsonRead.Truthy(Task("a")["allowed_protected_paths"]));
        Assert.Equal("needs_human", State("a"));
        Refused("infra/a.yml");
    }

    // -- automatic approval

    [Fact]
    public void Automatic_approval_of_a_plugin_has_its_name_in_the_records_and_in_what_the_session_reads()
    {
        Add("a");
        Command("auto_approve", new JsonObject { ["on"] = true });
        Command("auto_approve", new JsonObject { ["on"] = true });
        Tick();

        Recorded("включил автоодобрение");
        Assert.Equal("plugin:acme", (string?)Task("a")["auto_approve"]!["by"]);
        var prompt = JsonRead.Str(LastLaunched["prompt"]);
        Assert.Contains("The plugin Acme Board turned on automatic approval for this task: nobody answers", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("he user turned on", prompt, StringComparison.Ordinal);

        var session = Claude.Sessions[Sid("a", "planner")];
        session["state"] = "blocked";
        session["question"] = "Синий?";
        session["waitingFor"] = "Синий?";
        Tick();
        Assert.Contains("Nobody will answer the question of task a: the plugin Acme Board turned on automatic approval", LastResumed, StringComparison.Ordinal);

        Gh.AddPr(7, "a", body: FakeGh.Plan + "\n\n## Open questions\n- Синий или зелёный?\n");
        Report("a", "planner", "plan_ready", 7, complexity: "complex");
        Claude.FinishTurn(Sid("a", "planner"));
        Tick();
        Tick();
        Assert.Contains("Open questions of the plan of task a: the plugin Acme Board turned on", LastResumed, StringComparison.Ordinal);

        Command("auto_approve", new JsonObject { ["on"] = false });
        Tick();
        Assert.False(Task("a").ContainsKey("auto_approve"));
        Assert.Contains("выключил автоодобрение", (string?)Journal()[^1]["text"], StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_approval_of_a_goal_is_refused()
    {
        Add("a", new JsonObject { ["kind"] = "goal", ["state"] = "in_progress" });
        Command("auto_approve", new JsonObject { ["on"] = true });
        Tick();

        Assert.False(Task("a").ContainsKey("auto_approve"));
        Refused("не изменил автоодобрение");
    }

    // -- texts for the session

    [Fact]
    public void The_paths_of_a_plugin_and_of_the_user_are_told_apart()
    {
        var t = new JsonObject
        {
            ["id"] = "a",
            ["state"] = "in_progress",
            ["allowed_protected_paths"] = new JsonArray("infra/a.yml", "infra/b.yml"),
            ["paths_by"] = new JsonObject { ["infra/a.yml"] = "Acme Board" },
            ["path_request"] = new JsonArray("infra/c.yml"),
        };

        var one = P.PathsAllowedPrompt(t, Store.Config(), ["infra/a.yml"]);
        Assert.Contains("The plugin Acme Board, in place of the user, allowed these protected paths for task a: infra/a.yml.", one, StringComparison.Ordinal);
        Assert.Contains("Not allowed yet: infra/c.yml.", one, StringComparison.Ordinal);

        var both = P.PathsAllowedPrompt(t, Store.Config(), ["infra/a.yml", "infra/b.yml"]);
        Assert.Contains("task a: infra/a.yml. ", both, StringComparison.Ordinal);
        Assert.Contains("infra/b.yml", both, StringComparison.Ordinal);
        Assert.DoesNotContain("plugin", P.PathsAllowedPrompt(t, Store.Config(), ["infra/b.yml"]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("planner")]
    [InlineData("worker")]
    public void The_notes_of_the_paths_name_who_turned_automatic_approval_on(string role)
    {
        var t = Add("a", new JsonObject { ["pr"] = 7, ["auto_approve"] = Acme.Sign([]) });
        var cfg = Store.Config();
        string Prompt() => role == "planner" ? P.PlannerPrompt(Store, t, cfg) : P.WorkerPrompt(Store, t, cfg);

        Assert.Contains("the plugin Acme Board turned on automatic approval for this task", Prompt(), StringComparison.Ordinal);
        Assert.DoesNotContain("he user turned on automatic approval", Prompt(), StringComparison.Ordinal);

        t["auto_approve"] = new JsonObject { ["by"] = "panel" };
        Assert.Contains("the user turned on automatic approval for this task", Prompt(), StringComparison.Ordinal);
        Assert.Contains("The user turned on automatic approval for this task and is away: nobody answers questions", Prompt(), StringComparison.Ordinal);
        Assert.DoesNotContain("plugin Acme", Prompt(), StringComparison.Ordinal);
    }
}
