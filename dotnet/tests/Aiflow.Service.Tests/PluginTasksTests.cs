using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;
using Aiflow.PluginHost;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The tasks as a plugin sees them, and the tasks that it queues.</summary>
public sealed class PluginTasksTests : PluginQueueCase
{
    private readonly PluginTasks _tasks;
    private int _limit = 10;

    public PluginTasksTests() => _tasks = new PluginTasks(Access, Clock);

    private Task<QueuedTask> Queue(string key, string title = "Paint the fence", string text = "White.", string? project = null, string plugin = "acme") =>
        _tasks.EnqueueAsync(plugin, "Acme Board", new NewTask { Project = project ?? First.Id, Key = key, Title = title, Text = text }, () => _limit, default);

    private async Task<PluginCallException> Refused(Func<Task<QueuedTask>> call)
    {
        var before = Store.Tasks().Count;
        var error = await Assert.ThrowsAsync<PluginCallException>(call);
        Assert.Equal(before, Store.Tasks().Count);
        return error;
    }

    [Fact]
    public async Task A_task_of_a_plugin_is_a_usual_one_with_its_origin()
    {
        var queued = await Queue("idea-1", " Paint\nthe fence ");

        Assert.Equal((First.Id, "paint-the-fence", true), (queued.Project, queued.Id, queued.Created));
        var task = Store.Task("paint-the-fence")!;
        Assert.Equal(("new", "task", "Paint the fence", "White."),
            ((string?)task["state"], (string?)task["kind"], (string?)task["title"], (string?)task["text"]));
        Assert.Equal("""{"plugin":"acme","key":"idea-1"}""", task["queued_by"]!.ToJsonString());
        Assert.False(task.ContainsKey("auto_approve"));
        Assert.Equal([Root], Hurried);
        Assert.Contains("plugin Acme Board", (string?)LoggedEvents()[^1]["text"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "title", "text")]
    [InlineData("key", " \n", "text")]
    [InlineData("key", "title", "  ")]
    public async Task An_empty_field_is_refused(string key, string title, string text) =>
        Assert.Equal(PluginCallException.Failed, (await Refused(() => Queue(key, title, text))).Code);

    [Fact]
    public async Task Too_long_fields_and_projects_that_cannot_take_a_task_are_refused()
    {
        await Refused(() => Queue(new string('k', 201)));
        await Refused(() => Queue("key", text: new string('x', 20_001)));
        Assert.Contains("acme-nowhere", (await Refused(() => Queue("key", project: "acme-nowhere"))).Message, StringComparison.Ordinal);

        var bare = PluginProject.Of(Directory.CreateDirectory(Path.Combine(Project.Tmp, "bare")).FullName);
        Projects.Add(bare);
        Assert.Contains("bare", (await Refused(() => Queue("key", project: bare.Id))).Message, StringComparison.Ordinal);

        Assert.True((await Queue(new string('k', 200), text: new string('x', 20_000))).Created);
    }

    [Fact]
    public async Task The_key_finds_the_unfinished_task_whatever_the_call_says()
    {
        var first = await Queue("idea-1");

        var again = await Queue("idea-1", "Another title", "Another text", SecondId);
        Assert.Equal((first.Project, first.Id, false), (again.Project, again.Id, again.Created));
        Assert.Equal("White.", (string?)Store.Task(first.Id)!["text"]);
        Assert.Empty(Second.Tasks());

        // a new service, after a crash between the two calls, looks at the same files
        Assert.False((await new PluginTasks(Access, Clock).EnqueueAsync("acme", "Acme",
            new NewTask { Project = First.Id, Key = "idea-1", Title = "t", Text = "t" }, () => 10, default)).Created);

        Assert.True((await Queue("idea-1", plugin: "other")).Created);
        Assert.True((await Queue("IDEA-1", project: SecondId)).Created);
        Move(first.Id, "done");
        Clock.Now += TimeSpan.FromMinutes(1);
        var next = await Queue("idea-1");
        Assert.True(next.Created);
        Assert.NotEqual(first.Id, next.Id);
    }

    [Fact]
    public async Task Calls_at_the_same_time_make_one_task()
    {
        var queued = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Queue("idea-1"))));

        Assert.Single(queued, q => q.Created);
        Assert.Single(queued.Select(q => q.Id).Distinct());
        Assert.Single(Store.Tasks());
    }

    [Fact]
    public async Task Above_the_limit_a_call_names_it_and_the_limit_counts_unfinished_tasks_of_every_project()
    {
        _limit = 2;
        Add("of-the-user");
        var first = await Queue("1", "one");
        await Queue("2", "two", project: SecondId);

        var error = await Refused(() => Queue("3", "three"));
        Assert.Equal(PluginCallException.Limit, error.Code);
        Assert.Contains("at most 2", error.Message, StringComparison.Ordinal);
        Assert.False((await Queue("1")).Created); // the key comes first
        Assert.True((await Queue("1", plugin: "other")).Created);

        _limit = 1;
        Move(first.Id, "merged");
        Assert.Contains("at most 1", (await Refused(() => Queue("3", "three"))).Message, StringComparison.Ordinal);
        _limit = 2;
        Assert.True((await Queue("3", "three")).Created);
    }

    [Fact]
    public async Task The_list_has_the_newest_change_first_and_the_filters()
    {
        Add("old", new JsonObject { ["pr"] = 7 });
        Clock.Now += TimeSpan.FromHours(1);
        var own = await Queue("idea-1", project: SecondId);
        Clock.Now += TimeSpan.FromHours(1);
        var since = Clock.Now;
        Move("old", "merged");
        List<string> Ids(TaskFilter filter) => [.. _tasks.List("acme", filter).Tasks.Select(t => t.Id)];

        var all = _tasks.List("acme", new TaskFilter());
        Assert.Equal(["old", own.Id], all.Tasks.Select(t => t.Id));
        Assert.False(all.More);
        Assert.Equal((First.Id, TaskState.Merged, 7L, since), (all.Tasks[0].Project, all.Tasks[0].State, all.Tasks[0].PullRequest, all.Tasks[0].ChangedAt));
        Assert.Null(all.Tasks[0].QueuedBy);
        Assert.Null(all.Tasks[0].Text);
        Assert.Equal(("acme", "idea-1"), (all.Tasks[1].QueuedBy!.Plugin, all.Tasks[1].QueuedBy!.Key));
        Assert.Equal([own.Id], Ids(new TaskFilter { Unfinished = true }));
        Assert.Equal([own.Id], Ids(new TaskFilter { Own = true }));
        Assert.Equal(["old"], Ids(new TaskFilter { ChangedSince = since }));
        Assert.Equal([own.Id], Ids(new TaskFilter { Project = SecondId }));
        Assert.Throws<PluginCallException>(() => Ids(new TaskFilter { Project = "nope" }));

        Assert.Equal("White.", _tasks.Get(SecondId, own.Id)!.Text);
        Assert.Null(_tasks.Get(First.Id, own.Id));
    }

    [Fact]
    public void Each_task_has_its_kind()
    {
        Add("paint");
        Add("read", new JsonObject { ["kind"] = TaskStates.AgentKind });
        Add("old", new JsonObject { ["kind"] = null });

        Assert.Equal(["old task", "paint task", "read agent"], _tasks.List("acme", new TaskFilter()).Tasks.Select(t => $"{t.Id} {t.Kind}").Order());
        Assert.Equal("agent", _tasks.Get(First.Id, "read")!.Kind);
    }

    [Fact]
    public void A_long_list_says_that_there_is_more()
    {
        for (var i = 0; i < 501; i++)
        {
            Add($"t{i}");
        }

        var list = _tasks.List("acme", new TaskFilter());

        Assert.Equal((500, true), (list.Tasks.Count, list.More));
    }
}
