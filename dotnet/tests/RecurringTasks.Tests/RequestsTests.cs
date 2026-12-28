using System.Text.Json.Nodes;
using Aiflow.Plugin.Tasks;

namespace RecurringTasks.Tests;

public sealed class RequestsTests : IDisposable
{
    private readonly Bench _bench = new();

    public void Dispose() => _bench.Dispose();

    private async Task RefusedAsync(int status, string code, string method, string path, object? body = null)
    {
        var answer = await _bench.AskAsync(method, path, body);
        Assert.Equal((status, code), (answer.Status, (string?)answer.Json!["code"]));
    }

    [Fact]
    public async Task A_record_is_made_shown_changed_and_deleted()
    {
        var form = Bench.Form();
        form["name"] = "  Update\n the libraries ";
        var (status, made) = await _bench.AskAsync("POST", "records", form);
        Assert.Equal((201, "Update the libraries", "Update them all."), (status, (string?)made!["record"]!["name"], (string?)made["text"]));
        var id = (string)made["record"]!["id"]!;

        var state = (await _bench.AskAsync("GET", "state")).Json!;
        Assert.Equal(Bench.Project, (string?)state["projects"]![0]!["id"]);
        var row = state["records"]![0]!;
        Assert.Equal((id, "task", false, "0 9 * * *"), ((string?)row["id"], (string?)row["run"], (bool)row["waits"]!, (string?)row["schedule"]!["cron"]));
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 9, 0, 0, TimeSpan.Zero), (DateTimeOffset)row["next"]!);
        Assert.Null(row["text"]); // all texts together are too much for one answer

        var changed = (await _bench.AskAsync("PUT", $"records/{id}", Bench.Form("30 9 * * *", "Another"))).Json!;
        Assert.Equal("Another", (string?)changed["record"]!["name"]);

        Assert.Equal((204, null), await _bench.AskAsync("DELETE", $"records/{id}"));
        await RefusedAsync(404, "gone", "GET", $"records/{id}");
        await RefusedAsync(404, "gone", "DELETE", $"records/{id}");
        await RefusedAsync(404, "gone", "POST", $"records/{id}/run");
    }

    [Theory]
    [InlineData("name", "name", "\" \"")]
    [InlineData("name", "name", null)]
    [InlineData("text", "text", "\"\"")]
    [InlineData("project", "project", "\"lost\"")]
    [InlineData("agent", "run", "\"agent\"")]
    [InlineData("agent", "run", "\"robot\"")]
    [InlineData("kind", "schedule", null)]
    [InlineData("cron", "schedule", """{"kind":"cron","cron":"daily"}""")]
    [InlineData("never", "schedule", """{"kind":"cron","cron":"0 0 30 2 *"}""")]
    [InlineData("days", "schedule", """{"kind":"week","time":"09:00"}""")]
    [InlineData("every", "schedule", """{"kind":"hours","start":"2030-01-01T09:00"}""")]
    [InlineData("start", "schedule", """{"kind":"hours","every":5}""")]
    [InlineData("time", "schedule", """{"kind":"week","days":[1],"time":"24:00"}""")]
    [InlineData("json", "schedule", "7")]
    public async Task A_wrong_field_is_named(string code, string field, string? value)
    {
        var form = Bench.Form();
        form[field] = value is null ? null : JsonNode.Parse(value);
        await RefusedAsync(400, code, "POST", "records", form);
        var id = await _bench.AddAsync();
        await RefusedAsync(400, code, "PUT", $"records/{id}", form);
    }

    [Fact]
    public async Task The_limits()
    {
        await RefusedAsync(400, "json", "POST", "records", "{");
        await RefusedAsync(400, "json", "POST", "records", "null");
        await RefusedAsync(400, "name", "POST", "records", Bench.Form(name: new string('x', 201)));
        for (var i = 0; i < RecordStore.MaxRecords; i++)
        {
            await _bench.AddAsync();
        }

        await RefusedAsync(409, "too_many", "POST", "records", Bench.Form());
        Assert.Equal(404, (await _bench.AskAsync("GET", string.Empty)).Status);
        Assert.Equal(404, (await _bench.AskAsync("POST", "state")).Status);
    }

    [Fact]
    public async Task A_schedule_is_tried_without_a_save()
    {
        var next = (await _bench.AskAsync("POST", "schedule", new { kind = "week", days = new[] { 2 }, time = "08:00" })).Json!["next"]!.AsArray();
        Assert.Equal([8, 15, 22, 29, 5], next.Select(n => ((DateTimeOffset)n!).Day));
        await RefusedAsync(400, "days", "POST", "schedule", new { kind = "week", time = "08:00" });
        Assert.Empty(_bench.Records.All);
    }

    [Fact]
    public async Task Run_now_makes_a_task_and_leaves_the_schedule()
    {
        var id = await _bench.AddAsync();
        var (status, json) = await _bench.AskAsync("POST", $"records/{id}/run");
        Assert.Equal((200, "manual", "task-1"), (status, (string?)json!["runs"]![0]!["reason"], (string?)json["runs"]![0]!["task"]));

        var refused = await _bench.AskAsync("POST", $"records/{id}/run");
        Assert.Equal((409, "unfinished", Bench.Project, "task-1"),
            (refused.Status, (string?)refused.Json!["code"], (string?)refused.Json["project"], (string?)refused.Json["task"]));

        _bench.Aiflow.Set(0, TaskState.Done);
        await _bench.LookAtAsync(1, "09:00");
        Assert.Equal(2, _bench.Aiflow.Tasks.Count);
    }

    [Fact]
    public async Task Run_now_of_a_waiting_run_is_that_run()
    {
        var id = await _bench.AddAsync();
        _bench.Now = _bench.Now.AddHours(1);
        await _bench.AskAsync("POST", $"records/{id}/run");
        _bench.Aiflow.Set(0, TaskState.Done);
        await _bench.LookAsync();
        Assert.Equal(TaskRun.BySchedule, Assert.Single(_bench.Records.Find(id)!.Runs).Reason);
    }

    [Fact]
    public async Task Run_now_of_a_record_that_changes_meanwhile_starts_nothing()
    {
        var id = await _bench.AddAsync();
        _bench.Now = _bench.Now.AddHours(1); // its run is due, and the new schedule drops it
        _bench.Aiflow.Listing = () => _bench.AskAsync("PUT", $"records/{id}", Bench.Form("0 7 * * *")).Wait();

        await RefusedAsync(409, "changed", "POST", $"records/{id}/run");

        Assert.Empty(_bench.Aiflow.Asked);
        Assert.Empty(_bench.Records.Find(id)!.Runs);
    }

    [Fact]
    public async Task Run_now_works_on_a_paused_record_and_not_without_its_project()
    {
        var id = await _bench.AddAsync();
        Assert.True((bool)(await _bench.AskAsync("POST", $"records/{id}/pause")).Json!["record"]!["paused"]!);
        await _bench.AskAsync("POST", $"records/{id}/run");
        Assert.Single(_bench.Aiflow.Tasks);

        _bench.Aiflow.Known.Clear();
        await RefusedAsync(409, "no_project", "POST", $"records/{id}/run");
        // the record can still be changed
        Assert.Equal(200, (await _bench.AskAsync("PUT", $"records/{id}", Bench.Form(name: "Another"))).Status);
    }

    [Fact]
    public async Task A_record_of_an_agent_has_the_agent_and_why_it_cannot_start()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        var state = (await _bench.AskAsync("GET", "state")).Json!;
        Assert.Equal(("acme", "Acme", "Reader", "read"), ((string?)state["agents"]![0]!["plugin"], (string?)state["agents"]![0]!["pluginName"], (string?)state["agents"]![0]!["title"], (string?)state["agents"]![0]!["access"]));
        var row = state["records"]![0]!;
        Assert.Equal(("agent", "acme", "reader", null), ((string?)row["run"], (string?)row["agent"]!["plugin"], (string?)row["agent"]!["name"], (string?)row["problem"]));
        Assert.NotNull(row["next"]);

        foreach (var (change, reason) in new (Action, string)[]
        {
            (() => _bench.Aiflow.Agents[0] = _bench.Aiflow.Agents[0] with { Problem = "the plugin Acme is off" }, "the plugin Acme is off"),
            (_bench.Aiflow.Agents.Clear, "acme has no agent reader"),
        })
        {
            change();
            Assert.Equal(reason, (string?)(await _bench.AskAsync("GET", "state")).Json!["records"]![0]!["problem"]);
            var refused = await _bench.AskAsync("POST", $"records/{id}/run");
            Assert.Equal((409, "no_agent", reason), (refused.Status, (string?)refused.Json!["code"], (string?)refused.Json["reason"]));
        }

        Assert.Empty(_bench.Records.Find(id)!.Runs);

        // the agent that is gone can stay, and another one that is not there cannot come in its place
        Assert.Equal(200, (await _bench.AskAsync("PUT", $"records/{id}", Bench.AgentForm("the news"))).Status);
        await RefusedAsync(400, "agent", "PUT", $"records/{id}", Bench.AgentForm(agent: "writer"));
        await RefusedAsync(400, "agent", "POST", "records", Bench.AgentForm());
    }

    [Fact]
    public async Task The_input_of_an_agent_has_only_the_limit()
    {
        await RefusedAsync(400, "text", "POST", "records", Bench.AgentForm(new string('x', TaskRecord.MaxText + 1)));
        var id = await _bench.AddAsync(Bench.AgentForm("  "));
        Assert.Equal(string.Empty, _bench.Records.Find(id)!.Text);

        await _bench.AskAsync("PUT", $"records/{id}", Bench.Form());
        Assert.Equal((TaskRecord.Task, null), (_bench.Records.Find(id)!.What, _bench.Records.Find(id)!.Agent));
    }

    [Fact]
    public async Task A_record_of_a_newer_version_is_shown_and_never_started()
    {
        var id = await _bench.AddAsync();
        await File.WriteAllTextAsync(_bench.FilePath, (await File.ReadAllTextAsync(_bench.FilePath)).Replace("\"run\": \"task\"", "\"run\": \"robot\"", StringComparison.Ordinal));
        _bench.Start();
        await _bench.LookAtAsync(2, "09:00");
        await RefusedAsync(409, "unknown", "POST", $"records/{id}/run");
        Assert.Equal("robot", (string?)(await _bench.AskAsync("GET", $"records/{id}")).Json!["record"]!["run"]);
        Assert.Empty(_bench.Aiflow.Tasks);

        var form = Bench.Form(name: "Another");
        form["run"] = "robot";
        await _bench.AskAsync("PUT", $"records/{id}", form);
        Assert.Equal(("robot", "Another"), (_bench.Records.Find(id)!.What, _bench.Records.Find(id)!.Name)); // a change of the rest keeps it
    }
}
