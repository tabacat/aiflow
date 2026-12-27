using System.Text.Json.Nodes;
using Aiflow.Queue.Dispatch;

namespace Aiflow.Queue.Tests.Dispatch;

/// <summary>A task with automatic approval: the queue approves its plan and nobody answers its questions.</summary>
public sealed class AutoApproveTests : ProjectCase
{
    private const string Question = "Синий или зелёный?";

    private static JsonObject Flag() => new() { ["at"] = Ago(1), ["by"] = "cli" };

    private void Turn(bool on, string tid = "a") =>
        Store.Command(new JsonObject { ["cmd"] = "auto_approve", ["id"] = tid, ["on"] = on, ["by"] = "panel" });

    private void PlanReady(string tid = "a", int pr = 7, string? body = null)
    {
        Gh.AddPr(pr, tid, body: body ?? FakeGh.Plan);
        Report(tid, "planner", "plan_ready", pr, complexity: "complex");
        Claude.FinishTurn(Sid(tid, "planner"));
    }

    private void Asks(string role = "planner")
    {
        var session = Claude.Sessions[Sid("a", role)];
        session["state"] = "blocked";
        session["question"] = Question;
        session["waitingFor"] = Question;
    }

    private bool Approved => Gh.Labels(7).Contains("plan-approved");

    [Fact]
    public void The_queue_approves_the_plan_and_calls_nobody()
    {
        Add("a", new JsonObject { ["auto_approve"] = Flag() });
        Tick();
        Assert.Contains("aiflow approves the plan by itself", JsonRead.Str(LastLaunched["prompt"]), StringComparison.Ordinal);
        PlanReady();

        List<JsonObject> events = [.. Tick(), .. Tick()];

        Assert.True(Approved);
        Assert.Contains(State("a"), new[] { "approved", "in_progress" });
        Assert.Empty(Kinds(events).Intersect(Dispatcher.PlanCalls));
        // the quiet kind: the plan is ready, then it is approved
        var texts = Texts(events, "goal_plan");
        Assert.Contains("a: план одобрен очередью (автоодобрение) — PR #7", texts);
        Assert.All(texts, x => Assert.DoesNotContain("цел", x, StringComparison.Ordinal));
    }

    [Fact]
    public void A_plan_that_already_waits_is_approved_when_the_flag_is_turned_on()
    {
        ToPlanReview("a", 7);
        Tick();
        Assert.False(Approved); // without the flag it waits for the user

        Turn(true);
        Tick();

        Assert.True(Approved);
        Assert.Equal("panel", JsonRead.Str(Task("a")["auto_approve"]!["by"]));
    }

    [Fact]
    public void A_goal_task_with_the_flag_is_approved_when_the_goals_do_not_approve()
    {
        SetConfig(new JsonObject { ["goal_auto_approve"] = false });
        Add("a", new JsonObject { ["goal"] = "g" });
        Tick();
        PlanReady();
        Tick();
        Tick();
        Assert.False(Approved);

        Turn(true);
        Tick();
        Assert.True(Approved);
    }

    [Fact]
    public void An_amendment_that_the_plan_does_not_have_waits_for_the_new_plan()
    {
        ToPlanReview("a", 7);
        Store.Command(new JsonObject { ["cmd"] = "amend", ["id"] = "a", ["text"] = "ещё кнопку" });
        Turn(true);
        Tick();
        Tick();
        Assert.False(Approved);

        Report("a", "planner", "plan_ready", 7, complexity: "complex");
        Claude.FinishTurn(Sid("a", "planner"));
        Tick();
        Tick();
        Assert.True(Approved);
    }

    [Fact]
    public void A_paused_task_is_approved_only_after_it_is_resumed()
    {
        ToPlanReview("a", 7);
        Store.Command(new JsonObject { ["cmd"] = "hold", ["id"] = "a" });
        Turn(true);
        Tick();
        Tick();
        Assert.False(Approved);

        Store.Command(new JsonObject { ["cmd"] = "unhold", ["id"] = "a" });
        Tick();
        Tick();
        Assert.True(Approved);
    }

    [Fact]
    public void The_plan_check_and_the_answer_to_it_come_before_the_approval()
    {
        SetConfig(new JsonObject { ["plan_check"] = "advisory" });
        Add("a", new JsonObject { ["auto_approve"] = Flag() });
        Tick();
        PlanReady();
        Tick();
        Tick();
        Assert.Single(PlanChecks);
        Assert.False(Approved);
        AiflowJson.Write(Store.PlanReviewPath("a"), new JsonObject
        {
            ["at"] = Ago(0),
            ["pr"] = 7,
            ["status"] = "findings",
            ["findings"] = new JsonArray(new JsonObject { ["severity"] = "blocking", ["section"] = "Files", ["text"] = "нет такого файла" }),
        });
        Tick(); // the planner answers the findings
        Tick();
        Assert.False(Approved);

        Report("a", "planner", "plan_ready", 7, complexity: "complex");
        Claude.FinishTurn(Sid("a", "planner"));
        Tick();
        Tick();
        Assert.True(Approved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_question_of_the_planner_is_withdrawn(bool askedBeforeTheFlag)
    {
        Add("a", askedBeforeTheFlag ? null : new JsonObject { ["auto_approve"] = Flag() });
        Tick();
        Asks();
        if (askedBeforeTheFlag)
        {
            Assert.Single(Texts(Tick(), "needs_input"));
            Turn(true);
        }

        var events = Tick();

        Assert.Contains("Nobody will answer the question of task a: the user turned on automatic approval", LastResumed, StringComparison.Ordinal);
        Assert.Empty(Texts(events, "needs_input"));
        Tick(); // the session works again
        Assert.Null(Task("a")["waits"]);
        Assert.Single(Claude.Resumed);
    }

    [Fact]
    public void A_question_of_the_worker_is_withdrawn()
    {
        ToDelegated("a");
        Turn(true);
        Asks("worker");

        var events = Tick();

        Assert.Contains("Nobody will answer the question", LastResumed, StringComparison.Ordinal);
        Assert.Empty(Texts(events, "needs_input"));
    }

    [Theory]
    [InlineData("discuss")]
    [InlineData("ask")]
    public void A_question_in_a_talk_waits_for_the_user(string kind)
    {
        Add("a", new JsonObject { ["kind"] = kind, ["auto_approve"] = Flag() });
        Tick();
        Asks();

        Assert.Contains(Question, Assert.Single(Texts(Tick(), "needs_input")), StringComparison.Ordinal);
        Assert.Empty(Claude.Resumed);
    }

    [Fact]
    public void A_question_of_the_designer_waits_for_the_user()
    {
        SetConfig(new JsonObject { ["ui_preview"] = new JsonObject { ["command"] = "npm run storybook -- --port {port}" } });
        Add("a", new JsonObject { ["design"] = true, ["auto_approve"] = Flag() });
        Tick();
        Assert.Equal("designing", State("a"));
        Asks("designer");

        Assert.Contains(Question, Assert.Single(Texts(Tick(), "needs_input")), StringComparison.Ordinal);
        Assert.Empty(Claude.Resumed);
    }

    [Fact]
    public void Open_questions_of_the_plan_wake_the_planner_twice_and_then_the_user_is_called()
    {
        Add("a", new JsonObject { ["auto_approve"] = Flag() });
        Tick();
        PlanReady(body: FakeGh.Plan + "\n\n## Open questions\n- Синий или зелёный?\n");
        Tick();
        for (var i = 0; i < Dispatcher.GoalQuestionWakes; i++)
        {
            Tick();
            Assert.Contains("Nobody will answer the Open questions", LastResumed, StringComparison.Ordinal);
            Assert.DoesNotContain("goal", LastResumed, StringComparison.Ordinal);
            Report("a", "planner", "plan_ready", 7, complexity: "complex");
            Claude.FinishTurn(Sid("a", "planner"));
            Tick();
        }

        Tick();
        Assert.Equal(Dispatcher.GoalQuestionWakes, Claude.Resumed.Count);
        Assert.Equal("needs_human", State("a"));
        Assert.DoesNotContain("цел", JsonRead.Str(Task("a")["human_reason"]), StringComparison.Ordinal);
        Assert.False(Approved);
    }

    [Fact]
    public void When_it_is_turned_off_the_approval_stays_and_the_next_plan_and_question_wait()
    {
        ToPlanReview("a", 7);
        Patch("a", new JsonObject { ["goal_allowed_paths"] = new JsonArray("package.json") });
        Turn(true);
        Tick();
        Assert.True(Approved);

        Turn(false);
        Tick();
        Assert.True(Approved);
        Assert.Contains(State("a"), new[] { "approved", "in_progress" });
        Assert.False(Task("a").ContainsKey("auto_approve"));
        Assert.Equal(["package.json"], ((JsonArray)Task("a")["goal_allowed_paths"]!).Select(x => JsonRead.Str(x)));

        ToPlanReview("b", 8);
        Turn(true, "b");
        Turn(false, "b");
        Tick();
        Tick();
        Assert.DoesNotContain("plan-approved", Gh.Labels(8));

        Asks("worker");
        Assert.Single(Texts(Tick(), "needs_input"));
    }

    [Fact]
    public void A_task_that_becomes_a_session_loses_the_flag_and_its_question_waits()
    {
        Add("a", new JsonObject { ["auto_approve"] = Flag() });
        Tick();
        Report("a", "planner", "session");
        Claude.FinishTurn(Sid("a", "planner"));
        Tick();
        Assert.Equal("session", JsonRead.Str(Task("a")["kind"]));
        Assert.False(Task("a").ContainsKey("auto_approve"));

        Asks("worker");
        Assert.Single(Texts(Tick(), "needs_input"));

        Turn(true); // the command waited while the task became a session
        Tick();
        Assert.False(Task("a").ContainsKey("auto_approve"));
    }
}

/// <summary>Protected paths that a task with automatic approval asks for; there is no goal.</summary>
public sealed class AutoApprovePathTests : GoalCase
{
    private const string Ci = ".github/workflows/ci.yml";
    private const string Kept = ".claude/settings.json";

    private void Start(bool flag)
    {
        Add("a", flag ? new JsonObject { ["auto_approve"] = new JsonObject { ["at"] = Ago(1), ["by"] = "cli" } } : null);
        Tick();
    }

    // the planner stops and asks for this protected path; the events of the pass that reads it
    private List<JsonObject> AsksFor(string path)
    {
        Report("a", "planner", "blocked", summary: "нужен раннер", paths: [path]);
        Claude.FinishTurn(Sid("a", "planner"));
        return Tick();
    }

    [Fact]
    public void A_path_of_the_plan_is_allowed_when_the_queue_approves_it()
    {
        Start(flag: true);
        Plan("a", 12, paths: [Ci]);
        Tick();
        Tick();

        Assert.Contains(State("a"), new[] { "approved", "in_progress" });
        Assert.Equal([Ci], Granted("a"));
        Assert.False(Task("a").ContainsKey("path_request"));
    }

    private void AssertGranted()
    {
        Assert.Equal([Ci], Granted("a"));
        Assert.Equal("planning", State("a"));
        var note = Assert.Single(Task("a")["history"]!.AsArray(), h => JsonRead.Str(h!["note"]).Contains(Ci, StringComparison.Ordinal)
            && JsonRead.Str(h["note"]).StartsWith("aiflow разрешил", StringComparison.Ordinal));
        Assert.DoesNotContain("цел", JsonRead.Str(note!["note"]), StringComparison.Ordinal);
        var told = Assert.Single(Store.Events(100).OfType<JsonObject>().Select(e => JsonRead.Str(e["text"])),
            x => x.Contains("aiflow разрешил защищённые пути", StringComparison.Ordinal));
        Assert.DoesNotContain("цел", told, StringComparison.Ordinal);
    }

    [Fact]
    public void A_requested_path_is_allowed_and_the_task_goes_on()
    {
        Start(flag: true);

        var events = AsksFor(Ci);
        Tick();

        Assert.DoesNotContain("needs_human", Kinds(events));
        AssertGranted();
    }

    [Fact]
    public void A_task_that_already_stopped_for_a_path_goes_on_when_the_flag_is_turned_on()
    {
        Start(flag: false);
        Assert.Contains("needs_human", Kinds(AsksFor(Ci)));
        Assert.Empty(Granted("a"));

        Store.Command(new JsonObject { ["cmd"] = "auto_approve", ["id"] = "a", ["on"] = true, ["by"] = "cli" });
        Tick();
        Tick();

        AssertGranted();
    }

    [Fact]
    public void A_path_that_only_the_user_allows_calls_the_user()
    {
        Start(flag: true);

        var events = AsksFor(Kept);
        Tick();

        Assert.Contains("needs_human", Kinds(events));
        Assert.Equal("needs_human", State("a"));
        Assert.Empty(Granted("a"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_stop_stays_with_the_user(bool flagFirst)
    {
        Start(flagFirst);
        Assert.Contains("needs_human", Kinds(Stop("a", "ci")));
        if (!flagFirst)
        {
            Store.Command(new JsonObject { ["cmd"] = "auto_approve", ["id"] = "a", ["on"] = true, ["by"] = "cli" });
        }

        Tick();
        Tick();
        Assert.Equal("needs_human", State("a"));
    }
}
