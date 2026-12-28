using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Events;
using Aiflow.PluginHost;
using Aiflow.Queue;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The events of the queue for the plugins: each once, in order, and a loss is told.</summary>
public sealed class EventJournalTests : PluginQueueCase
{
    private EventJournal _journal;

    public EventJournalTests()
    {
        _journal = Open();
        _journal.SetReaders(["acme"], "acme");
    }

    private string Folder => Path.Combine(Home, "app-plugins");

    private string Database => Path.Combine(Folder, EventJournal.FileName);

    public override void Dispose()
    {
        _journal.Dispose();
        base.Dispose();
    }

    private EventJournal Open() => new(Folder, () => Projects, Clock, LogText.WriteLine);

    /// <summary>The service ends, <paramref name="meanwhile"/> happens, and it starts again.</summary>
    private void Restart(Action meanwhile)
    {
        _journal.Dispose();
        meanwhile();
        _journal = Open();
        _journal.SetReaders(["acme"]);
        _journal.Scan();
    }

    private EventBatch Read(string plugin = "acme", int max = 100) => _journal.ReadAsync(plugin, max, TimeSpan.Zero, default).Result;

    /// <summary>What a scan adds for the plugin, confirmed.</summary>
    private List<string> New(string plugin = "acme")
    {
        _journal.Scan();
        var batch = Read(plugin);
        Assert.False(batch.Missed);
        _journal.Confirm(plugin, batch.Last);
        return Lines(batch);
    }

    private static List<string> Lines(EventBatch batch) =>
        [.. batch.Events.Select(e => $"{e.Type["task.".Length..]} {e.Task}{(e.From is null ? "" : $" {e.From}>{e.To}")}{(e.Reason is null ? "" : $" {e.Reason}")}")];

    [Fact]
    public void Each_transition_gives_its_events()
    {
        Add("a", new JsonObject { ["pr"] = 7, ["queued_by"] = new JsonObject { ["plugin"] = "acme", ["key"] = "k" } });
        _journal.Scan();
        var e = Assert.Single(Read().Events);
        Assert.Equal((EventType.Queued, First.Id, "a", 7L, Clock.Now), (e.Type, e.Project, e.Task, e.PullRequest, e.At));
        Assert.Equal(("acme", "k"), (e.QueuedBy!.Plugin, e.QueuedBy.Key));
        Assert.Equal(["queued a"], New());

        Move("a", "planning");
        Assert.Equal(["state_changed a queued>planning"], New());
        Move("a", "plan_check"); // the same state for a plugin
        Assert.Empty(New());
        Move("a", "plan_review");
        Assert.Equal(["state_changed a planning>plan_review", "needs_user a planning>plan_review plan"], New());
        Move("a", "needs_human");
        Assert.Equal(["state_changed a plan_review>needs_user", "needs_user a plan_review>needs_user stopped"], New());
        foreach (var end in new[] { "merged", "done", "cancelled" })
        {
            Move("a", "in_progress");
            New();
            Move("a", end);
            Assert.Equal([$"state_changed a working>{end}", $"finished a working>{end}"], New());
        }
    }

    [Fact]
    public void An_event_has_the_kind_of_its_task_and_one_of_an_older_aiflow_has_none()
    {
        Add("paint");
        Add("read", new JsonObject { ["kind"] = TaskStates.AgentKind });
        _journal.Scan();
        Assert.Equal(["paint task", "read agent"], Read().Events.Select(e => $"{e.Task} {e.Kind}").Order());

        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            db.Open();
            using var old = db.CreateCommand();
            old.CommandText = "UPDATE event SET body = json_remove(body, '$.kind');";
            Assert.Equal(2, old.ExecuteNonQuery());
        }

        Assert.All(Read().Events, e => Assert.Null(e.Kind));
    }

    [Theory]
    [InlineData("""{"auto_approve": {"by": "panel"}}""")]
    [InlineData("""{"goal": "big"}""")]
    [InlineData("""{"direct": true}""")]
    public void A_plan_that_does_not_wait_for_the_user_is_no_question(string fields)
    {
        Add("a", Json(fields));
        New();
        Move("a", "plan_review");

        Assert.Equal(["state_changed a queued>plan_review"], New());
    }

    [Fact]
    public void Entries_of_the_history_without_a_number_give_no_events()
    {
        Add("a");
        New();
        Patch("a", new JsonObject
        {
            ["history"] = new JsonArray([.. Store.Task("a")!["history"]!.AsArray().Select(h => h!.DeepClone()),
                Json("""{"at": "2026-03-01T10:00:00+00:00", "from": "new", "to": "new", "event": "models"}"""),
                Json("""{"at": "2026-03-01T10:00:00+00:00", "event": "split", "into": ["b"]}"""),
                Json("""{"at": "2026-03-01T10:00:00+00:00", "event": "amendment_moved", "n": [1], "to": "b"}""")]),
        });
        Assert.Empty(New());

        Add("old", Json("""{"history": [{"at": "2026-02-01T10:00:00+00:00", "from": "new", "to": "planning"}], "state": "planning"}"""));
        Assert.Empty(New());
        Move("old", "in_progress"); // the first numbered one of a task of an old version
        Assert.Equal(["state_changed old planning>working"], New());
    }

    [Fact]
    public void A_transition_of_the_time_without_the_service_comes_once_and_in_order()
    {
        Restart(() =>
        {
            Add("b");
            Clock.Now += TimeSpan.FromSeconds(5);
            Add("a");
            Clock.Now += TimeSpan.FromSeconds(5);
            Move("b", "planning");
        });
        Restart(() => { });
        _journal.Scan(First);

        var batch = Read();
        Assert.Equal(["queued b", "queued a", "state_changed b queued>planning"], Lines(batch));
        Assert.True(batch.Events[0].Number < batch.Events[1].Number && batch.Events[1].Number < batch.Events[2].Number);
        Assert.Equal(batch.Events[2].Number, batch.Last);
    }

    [Fact]
    public void Unconfirmed_events_come_again_and_each_plugin_has_its_own_place()
    {
        _journal.SetReaders(["acme", "other"], "other");
        Add("a");
        Add("b");
        _journal.Scan();

        var part = Read(max: 1);
        Assert.Equal(["queued a"], Lines(part));
        Assert.Equal(part.Events[0].Number, part.Last);
        Assert.Equal(["queued a", "queued b"], Lines(Read()));
        _journal.Confirm("acme", part.Last);
        Assert.Equal(["queued b"], Lines(Read()));
        _journal.Confirm("acme", part.Last - 1); // an older number changes nothing
        Assert.Equal(["queued b"], Lines(Read()));
        Assert.Throws<PluginCallException>(() => _journal.Confirm("acme", part.Last + 100));
        Assert.Equal(["queued a", "queued b"], Lines(Read("other")));
        _journal.SetReaders(["acme"]);
        Assert.IsType<PluginCallException>(Assert.Throws<AggregateException>(() => Read("other")).InnerException);
    }

    [Fact]
    public void A_new_reader_gets_only_what_comes_later()
    {
        Add("a");
        _journal.SetReaders(["acme", "other"], "other"); // no scan saw the task yet
        Add("b");

        Assert.Equal(["queued b"], New("other"));
        Assert.Equal(["queued a", "queued b"], New());
        _journal.SetReaders(["acme"]);
        Add("c");
        _journal.Scan();
        _journal.SetReaders(["acme", "other"], "other"); // removed and installed again
        Assert.Empty(New("other"));
    }

    [Fact]
    public void After_thirty_days_the_events_go_and_the_plugin_is_told()
    {
        _journal.SetReaders(["acme", "other"], "other");
        Add("a");
        Assert.Equal(["queued a"], New("other"));
        Clock.Now += TimeSpan.FromDays(29);
        Add("b");
        _journal.Scan();
        Assert.False(Read().Missed);

        Clock.Now += TimeSpan.FromDays(2);
        _journal.Scan();
        var batch = Read();
        Assert.True(batch.Missed);
        Assert.Equal(["queued b"], Lines(batch));
        Assert.False(Read("other").Missed); // it had confirmed what is gone

        Clock.Now += TimeSpan.FromDays(30);
        _journal.Scan();
        batch = Read();
        Assert.True(batch.Missed);
        Assert.Empty(batch.Events);
        _journal.Confirm("acme", batch.Last);
        Assert.False(Read().Missed);
    }

    [Fact]
    public void A_gap_in_the_numbers_is_a_loss()
    {
        Add("a");
        New();
        Move("a", "planning");
        Move("a", "plan_review");
        var history = Store.Task("a")!["history"]!.AsArray();
        Patch("a", new JsonObject { ["history"] = new JsonArray(history[^1]!.DeepClone()) });
        _journal.Scan();

        var batch = Read();
        Assert.True(batch.Missed);
        Assert.Equal("state_changed a planning>plan_review", Lines(batch)[0]);
        _journal.Confirm("acme", batch.Last);
        Move("a", "approved");
        Assert.Equal(["state_changed a plan_review>approved"], New());
    }

    [Fact]
    public void A_new_project_gives_only_what_happened_after_it_was_added()
    {
        var root = Path.Combine(Project.Tmp, "acme");
        AiflowJson.Write(Path.Combine(root, ".aiflow", "config.json"), new JsonObject());
        var store = new Store(root, Clock);
        store.SaveTask(TaskIntake.NormalizeTask(new JsonObject { ["id"] = "a", ["text"] = "x" }, Clock));
        Clock.Now += TimeSpan.FromMinutes(1);
        Projects.Add(PluginProject.Of(root, Clock.Now));
        Move("a", "planning", store);

        Assert.Equal(["state_changed a queued>planning"], New());
    }

    [Fact]
    public void An_id_used_again_gives_the_end_of_the_old_task_and_the_whole_new_one()
    {
        Add("a");
        New();
        Restart(() =>
        {
            Clock.Now += TimeSpan.FromMinutes(1);
            Move("a", "cancelled");
            Clock.Now += TimeSpan.FromMinutes(1);
            QueueIntake.Enqueue(new IntakeCall(Store, () => [TaskIntake.NormalizeTask(new JsonObject { ["id"] = "a", ["text"] = "again" }, Clock)]), Clock);
            Move("a", "planning");
        });

        Assert.Equal(["state_changed a queued>cancelled", "finished a queued>cancelled", "queued a", "state_changed a queued>planning"], New());
        Assert.Empty(New());
    }

    [Fact]
    public void A_damaged_file_is_set_aside_and_the_plugin_is_told()
    {
        Add("a");
        New();
        var before = Read().Last;
        Restart(() => File.WriteAllText(Database, new string('x', 5000)));

        Assert.True(File.Exists(Database + ".bad"));
        Assert.Contains(EventJournal.FileName, LogText.ToString(), StringComparison.Ordinal);
        var batch = Read();
        Assert.True(batch.Missed);
        Assert.Empty(batch.Events); // the old events do not come a second time
        Assert.True(batch.Last > before);
        _journal.Confirm("acme", batch.Last);
        Move("a", "planning");
        Assert.Equal(["state_changed a queued>planning"], New());
    }

    [Fact]
    public async Task A_reading_waits_for_an_event_and_ends_with_the_call()
    {
        var reading = _journal.ReadAsync("acme", 100, TimeSpan.FromMinutes(1), default);
        await Task.Delay(50);
        Assert.False(reading.IsCompleted);
        Add("a");
        _journal.Scan();
        Assert.Equal(["queued a"], Lines(await reading.WaitAsync(TimeSpan.FromSeconds(10))));

        _journal.Confirm("acme", Read().Last);
        using var end = new CancellationTokenSource();
        reading = _journal.ReadAsync("acme", 100, TimeSpan.FromMinutes(1), end.Token);
        await end.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
