using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Tests;

/// <summary><c>aiflow auto-approve</c> and the field <c>auto_approve</c> of <c>aiflow enqueue</c>.</summary>
public sealed class AutoApproveCommandTests : ControlCase
{
    private bool Flagged(string tid) => TaskStates.IsAutoApproved(Task(tid));

    /// <summary>The next runs are calls from this session; a task session has a guard file, the coordinator has none.</summary>
    private void CallFrom(string variable, string sid, bool ofTask)
    {
        Variables[variable] = sid;
        if (ofTask)
        {
            AiflowJson.Write(Path.Combine(Env.AiflowHome, "guard", $"{sid}.json"), new JsonObject { ["task"] = "a", ["role"] = "planner" });
        }
    }

    private void AddKinds()
    {
        Add("a", new JsonObject { ["state"] = "in_progress" });
        Add("goal", new JsonObject { ["kind"] = "goal", ["state"] = "goal_waiting" });
        Add("live", new JsonObject { ["kind"] = "session", ["state"] = "in_progress" });
        Add("done", new JsonObject { ["state"] = "merged" });
    }

    [Fact]
    public void Ids_are_turned_on_and_off()
    {
        Add("a", new JsonObject { ["state"] = "in_progress" });
        Add("b", new JsonObject { ["state"] = "in_progress" });

        var on = Run("auto-approve", "a", $"{Path.GetFileName(Root)}/b");
        Assert.True(on.Code == 0, on.Err);
        Assert.Contains("Автоодобрение включено: a, ", on.Out);
        Assert.True(Flagged("a") && Flagged("b"));
        Assert.Equal("cli", JsonRead.Str(Task("a")["auto_approve"]!["by"]));

        var again = Run("auto-approve", "a");
        Assert.Equal((0, "Пропущена: a — уже включено\n"), (again.Code, again.Out));

        Assert.Equal(0, Run("auto-approve", "a", "--off").Code);
        Assert.False(Flagged("a"));
        Assert.True(Flagged("b"));
    }

    [Fact]
    public void All_takes_the_tasks_that_can_have_it_and_names_the_others()
    {
        AddKinds();
        using var _ = new Releaser(Service());

        var (code, stdout, _) = Run("auto-approve", "--all");

        Assert.Equal(0, code);
        Assert.Contains("Автоодобрение включено: a\n", stdout);
        Assert.Contains("Пропущена: goal — это цель", stdout);
        Assert.Contains("Пропущена: live — это интерактивная сессия", stdout);
        Assert.DoesNotContain("done", stdout);
        var cmd = Assert.Single(Commands());
        Assert.Equal(("auto_approve", "a", true), (JsonRead.Str(cmd["cmd"]), JsonRead.Str(cmd["id"]), (bool)cmd["on"]!));
    }

    [Theory]
    [InlineData("goal", "это цель")]
    [InlineData("live", "это интерактивная сессия")]
    [InlineData("done", "задача уже завершена")]
    public void A_named_task_that_cannot_have_it_is_an_error_and_the_others_change(string tid, string why)
    {
        AddKinds();
        var (code, stdout, _) = Run("auto-approve", tid, "a");
        Assert.Equal(1, code);
        Assert.Contains($"Пропущена: {tid} — {why}", stdout);
        Assert.True(Flagged("a"));
        Assert.False(Flagged(tid));
    }

    [Fact]
    public void Ids_or_all_but_not_both_and_not_nothing()
    {
        Add("a");
        Assert.StartsWith("aiflow: нужны id задач или --all", Run("auto-approve").Err);
        Assert.StartsWith("aiflow: нужны id задач или --all", Run("auto-approve", "a", "--all").Err);
        Assert.Equal((1, "", "aiflow: нет задачи zz\n"), Run("auto-approve", "a", "zz"));
        Assert.False(Flagged("a"));
    }

    [Theory]
    [InlineData("CLAUDE_CODE_SESSION_ID", "0f7c1c52-6a53-4b8e-9d55-0d3f5a1b2c3d")]
    [InlineData("AIFLOW_SESSION", "codex-0a1b2c3d")]
    public void The_session_of_a_task_can_only_turn_it_off(string variable, string sid)
    {
        Add("a", new JsonObject { ["state"] = "in_progress" });
        CallFrom(variable, sid, ofTask: true);

        Assert.StartsWith("aiflow: сессия задачи не включает автоодобрение", Run("auto-approve", "a").Err);
        Assert.StartsWith("aiflow: сессия задачи не включает автоодобрение", Run("auto-approve", "--all").Err);
        Assert.False(Flagged("a"));

        Patch("a", new JsonObject { ["auto_approve"] = new JsonObject { ["at"] = Ago(1), ["by"] = "panel" } });
        Assert.Equal(0, Run("auto-approve", "a", "--off").Code);
        Assert.False(Flagged("a"));
    }

    [Fact]
    public void The_coordinator_turns_it_on()
    {
        Add("a", new JsonObject { ["state"] = "in_progress" });
        CallFrom("CLAUDE_CODE_SESSION_ID", "0f7c1c52-6a53-4b8e-9d55-0d3f5a1b2c3d", ofTask: false);
        Assert.Equal(0, Run("auto-approve", "a").Code);
        Assert.True(Flagged("a"));
    }

    // -- aiflow enqueue

    private string One(string id, JsonObject? fields = null)
    {
        var o = new JsonObject { ["id"] = id, ["text"] = "сделать", ["auto_approve"] = true };
        foreach (var (key, value) in fields ?? [])
        {
            o[key] = value?.DeepClone();
        }

        return WriteTasks(o);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("ask")]
    [InlineData("discuss")]
    public void Enqueue_stores_the_flag(string kind)
    {
        var (code, _, stderr) = Run("enqueue", One("n", new JsonObject { ["kind"] = kind }));
        Assert.True(code == 0, stderr);
        Assert.Equal("enqueue", JsonRead.Str(Task("n")["auto_approve"]!["by"]));
    }

    [Fact]
    public void Enqueue_refuses_it_for_a_goal_an_interactive_task_and_from_a_task_session()
    {
        Assert.Equal(1, Run("enqueue", One("n", new JsonObject { ["kind"] = "goal" })).Code);
        Assert.Equal(1, Run("enqueue", One("n", new JsonObject { ["kind"] = "session" })).Code);
        Assert.Equal(1, Run("enqueue", One("n", new JsonObject { ["interactive"] = true })).Code);
        CallFrom("AIFLOW_SESSION", "codex-0a1b2c3d", ofTask: true);
        Assert.StartsWith("aiflow: сессия задачи не включает автоодобрение", Run("enqueue", One("n")).Err);
        Assert.Null(Store.Task("n"));
    }

    [Fact]
    public void The_parts_of_a_split_task_get_its_flag_also_from_its_own_session()
    {
        Add("big", new JsonObject { ["auto_approve"] = new JsonObject { ["at"] = Ago(1), ["by"] = "panel" } });
        CallFrom("AIFLOW_SESSION", "codex-0a1b2c3d", ofTask: true);
        var (code, _, stderr) = Run("enqueue", "--split-of", "big", WriteTasks(new JsonObject { ["id"] = "p2", ["text"] = "вторая часть" }));
        Assert.True(code == 0, stderr);
        Assert.True(Flagged("p2"));
    }
}
