using System.Text.Json.Nodes;

namespace Aiflow.Core.Tests;

/// <summary>A plugin that decides in place of the user, and what it leaves in a task and in the settings.</summary>
public sealed class ActorTests : IDisposable
{
    private static readonly Actor Acme = new("acme", "Acme Board");

    private readonly TempProject _p = new();

    public void Dispose() => _p.Dispose();

    [Fact]
    public void A_plugin_is_read_back_from_a_command_and_the_user_is_not_one()
    {
        Assert.Equal(Acme, Actor.Of(Acme.Sign([])));
        Assert.Null(Actor.Of(null));
        Assert.Null(Actor.Of([]));
        Assert.Null(Actor.Of(new JsonObject { ["by"] = "panel" }));
        Assert.Null(Actor.Of(new JsonObject { ["by"] = "plugin:" }));
        Assert.Equal("acme", Actor.Of(new JsonObject { ["by"] = "plugin:acme" })!.Name);
    }

    [Fact]
    public void A_name_is_one_short_line()
    {
        Assert.Equal("Acme Board", new Actor("acme", " Acme\n\n Board ").Name);
        Assert.Equal(100, new Actor("acme", new string('x', 500)).Name.Length);
    }

    private JsonObject Stopped()
    {
        var t = new JsonObject
        {
            ["id"] = "a",
            ["state"] = "needs_human",
            ["path_request"] = new JsonArray("infra/a.yml", "src/b.cs"),
            ["history"] = new JsonArray(new JsonObject { ["from"] = "in_review", ["to"] = "needs_human", ["code"] = "paths", ["seq"] = 3 }),
        };
        _p.Store.SaveTask(t);
        return t;
    }

    [Fact]
    public void An_act_of_a_plugin_is_no_stop_and_no_transition()
    {
        var t = Stopped();

        ProtectedPaths.ApplyPluginPaths(_p.Store, t, ["infra/a.yml"], _p.Store.Config(), Acme);

        Assert.Equal("paths", TaskHistory.StopCode(t));
        Assert.Equal("in_review", (string?)TaskHistory.LastStop(t)!["from"]);
        Assert.Equal([3L], TaskHistory.Transitions(t).Select(x => x.Seq));
    }

    [Fact]
    public void The_stage_the_step_and_the_rounds_of_a_goal_are_read_past_the_act_of_a_plugin()
    {
        JsonObject Waiting(string kind, string from, string code)
        {
            var t = new JsonObject
            {
                ["id"] = "a",
                ["kind"] = kind,
                ["state"] = "needs_human",
                ["history"] = new JsonArray(new JsonObject { ["at"] = "2026-12-13T10:00:00+00:00", ["from"] = from, ["to"] = "needs_human", ["code"] = code }),
            };
            Acme.Record(_p.Store, t, "включил", "turned on", new FixedClock(new DateTimeOffset(2026, 12, 13, 11, 0, 0, TimeSpan.Zero)));
            return t;
        }

        var task = Waiting("task", "designing", "asks");
        Assert.Equal(DesignStage.Role, DesignStage.CurrentRoles(task)[0]);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal([(1, true), (1, true)], TaskStates.StepSpans(task, clock).Select(s => (s.Station, s.Human)));
        Assert.Equal("1", TaskStates.StepFinder(task, clock)("2026-12-13T11:30:00Z"));

        Assert.True(Goals.OutOfRounds(Waiting("goal", "goal_working", "goal_rounds")));
        Assert.False(Goals.OutOfRounds(Waiting("goal", "goal_working", "tool")));
    }

    [Fact]
    public void The_users_permission_of_the_same_path_takes_the_plugin_away_and_ends_the_request()
    {
        var t = Stopped();
        ProtectedPaths.ApplyPluginPaths(_p.Store, t, ["infra/a.yml"], _p.Store.Config(), Acme);
        Assert.Equal("""{"infra/a.yml":"Acme Board"}""", t["paths_by"]!.ToJsonString());
        Assert.Equal("""["src/b.cs"]""", t["path_request"]!.ToJsonString());

        ProtectedPaths.ApplyAllowedPaths(_p.Store, t, ["docs/**"]);
        Assert.Equal("человек разрешил защищённые пути: docs/**; плагин «Acme Board» разрешил защищённые пути: infra/a.yml", (string?)t["retry_note"]);
        Assert.False(t.ContainsKey("path_request"));

        ProtectedPaths.ApplyAllowedPaths(_p.Store, t, ["infra/a.yml"]);
        Assert.False(t.ContainsKey("paths_by"));
        Assert.DoesNotContain("плагин", (string?)t["retry_note"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changes_of_the_settings_at_the_same_time_are_all_kept()
    {
        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => _p.Store.SetConfig("acme" + i, i))));

        Assert.All(Enumerable.Range(0, 6), i => Assert.Equal(i, (int)_p.Store.UserConfig()!["acme" + i]!));
    }

    [Fact]
    public void A_change_that_is_taken_back_writes_nothing()
    {
        var file = Path.Combine(_p.Root, ".aiflow", "config.json");
        var before = File.ReadAllText(file);

        _p.Store.EditConfig(user =>
        {
            user["acme"] = 1;
            return false;
        });
        Assert.Throws<AiflowError>(() => _p.Store.EditConfig(_ => throw new AiflowError("no")));

        Assert.Equal(before, File.ReadAllText(file));
        _p.Store.SetConfig("acme", 2); // the lock is free again
    }
}
