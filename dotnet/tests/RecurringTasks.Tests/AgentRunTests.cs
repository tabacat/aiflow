using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Tasks;

namespace RecurringTasks.Tests;

/// <summary>What is different when a record starts an agent; the rest of <see cref="RunnerTests"/> is the same code for both kinds.</summary>
public sealed class AgentRunTests : IDisposable
{
    private readonly Bench _bench = new();

    private FakeAiflow Aiflow => _bench.Aiflow;

    public void Dispose() => _bench.Dispose();

    private IReadOnlyList<TaskRun> Runs(string id) => _bench.Records.Find(id)!.Runs;

    private void Set(string? problem) => Aiflow.Agents[0] = Aiflow.Agents[0] with { Problem = problem };

    [Fact]
    public async Task A_due_record_starts_its_agent_once_and_an_agent_that_waits_for_the_user_holds_the_next_run()
    {
        var id = await _bench.AddAsync(Bench.AgentForm("the news"));
        _bench.Now = _bench.Now.AddDays(10);
        await _bench.LookAsync();
        await _bench.LookAsync();

        var run = Assert.Single(Aiflow.Runs);
        Assert.Equal((Bench.Project, "acme", "reader", $"{id}-1", "Update the libraries", "the news"),
            (run.Project, run.Plugin, run.Agent, run.Key, run.Title, run.Input));
        Assert.Equal((TaskRun.Missed, "task-1", "agent"), (Runs(id)[0].Reason, Runs(id)[0].Task, Runs(id)[0].Kind));
        Assert.Empty(Aiflow.Asked);

        Aiflow.Set(0, TaskState.NeedsUser);
        await _bench.LookAtAsync(12, "09:00");
        Assert.Single(Aiflow.Tasks);
        Aiflow.Set(0, TaskState.Cancelled);
        await _bench.LookAtAsync(12, "09:01");
        Assert.Equal(2, Aiflow.Tasks.Count);
        Assert.Null(Runs(id)[0].Result); // a cancelled run has none
    }

    [Fact]
    public async Task A_run_waits_for_its_agent_and_then_starts_once()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        Set("the plugin Acme is off");
        await _bench.LookAtAsync(1, "09:00");
        await _bench.LookAtAsync(3, "09:00");
        Assert.Empty(Runs(id));
        Assert.Empty(Aiflow.Runs);
        Assert.Empty(Aiflow.Log);

        Set(null);
        await _bench.LookAtAsync(3, "09:30");
        await _bench.LookAtAsync(3, "10:00");
        Assert.Equal($"{id}-1", Assert.Single(Aiflow.Runs).Key);
    }

    [Fact]
    public async Task A_record_without_a_chosen_agent_is_shown_and_waits()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        _bench.Records.Update(id, r => r with { Agent = null });
        _bench.Start();
        await _bench.LookAtAsync(1, "09:00");
        Assert.Empty(Aiflow.Tasks);

        var row = (await _bench.AskAsync("GET", "state")).Json!["records"]![0]!;
        Assert.Equal(("no agent is selected", true), ((string?)row["problem"], (bool)row["waits"]!));
    }

    [Fact]
    public async Task A_refused_start_is_tried_again_and_waits_without_tries_when_the_agent_goes()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        Aiflow.Before = () => throw new PluginLimitException("at most 10 tasks are allowed");
        await _bench.LookAtAsync(1, "09:00");
        Assert.Equal((1, "at most 10 tasks are allowed"), (Runs(id)[0].Tries, Runs(id)[0].Error));

        Aiflow.Before = null;
        Set("the agent is closed");
        await _bench.LookAtAsync(1, "09:30");
        Assert.Equal((1, 1), (Runs(id)[0].Tries, Aiflow.Runs.Count));

        Set(null);
        await _bench.LookAtAsync(1, "09:31");
        Assert.Equal(("task-1", null), (Assert.Single(Runs(id)).Task, Runs(id)[0].Error));
    }

    /// <summary>The process ends after the call and before the save; the agent is gone at the next start.</summary>
    [Fact]
    public async Task After_a_crash_in_the_call_the_run_is_found_also_without_its_agent()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        Aiflow.After = () => throw new OperationCanceledException("the process ends");
        _bench.Now = _bench.Now.AddHours(1);
        await Assert.ThrowsAnyAsync<Exception>(() => _bench.Runner.RunNowAsync(id, default));
        Aiflow.After = null;
        Aiflow.Set(0, TaskState.Done);
        Aiflow.Agents.Clear();
        _bench.Start();

        await _bench.LookAtAsync(1, "09:30");

        Assert.Single(Aiflow.Tasks);
        Assert.Equal(("task-1", TaskState.Done), (Assert.Single(Runs(id)).Task, Runs(id)[0].State));
    }

    [Fact]
    public async Task A_change_of_the_kind_waits_for_the_unfinished_task_and_a_saved_run_starts_what_the_record_says_now()
    {
        var id = await _bench.AddAsync();
        await _bench.LookAtAsync(1, "09:00");
        await _bench.AskAsync("PUT", $"records/{id}", Bench.AgentForm());
        await _bench.LookAtAsync(2, "09:00");
        Assert.Empty(Aiflow.Runs);

        Aiflow.Set(0, TaskState.Merged);
        Aiflow.Before = () => throw new PluginException("busy");
        await _bench.LookAtAsync(2, "09:10");
        Aiflow.Before = null;
        await _bench.AskAsync("PUT", $"records/{id}", Bench.Form());
        await _bench.LookAtAsync(2, "09:20");

        Assert.Equal($"{id}-2", Assert.Single(Aiflow.Runs).Key);
        Assert.Equal([$"{id}-1", $"{id}-2"], Aiflow.Asked.Select(t => t.Key));
        Assert.Equal([TaskRecord.Task, TaskRecord.Task], Runs(id).Select(r => r.Kind));
    }

    /// <summary>The page changes the record between the look at the agent and the save.</summary>
    [Fact]
    public async Task An_agent_that_is_changed_meanwhile_is_not_started_unasked()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        Aiflow.Agents.Add(Aiflow.Agents[0] with { Name = "writer", Problem = "no CLI fits" });
        Aiflow.Listing = () =>
        {
            Aiflow.Listing = null;
            _bench.AskAsync("PUT", $"records/{id}", Bench.AgentForm(agent: "writer")).Wait();
        };
        var answer = await _bench.AskAsync("POST", $"records/{id}/run");
        Assert.Equal((409, "changed"), (answer.Status, (string?)answer.Json!["code"]));
        Assert.Empty(Aiflow.Runs);
    }

    [Theory]
    [InlineData(" Two news. ", "Two news.")]
    [InlineData(null, "")]
    [InlineData("", "")]
    public async Task The_beginning_of_the_result_is_saved(string? result, string saved)
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        await _bench.LookAtAsync(1, "09:00");
        Aiflow.Result = () => result;
        Aiflow.Set(0, TaskState.Done);
        await _bench.LookAtAsync(1, "10:00");
        Assert.Equal(saved, Runs(id)[0].Result);

        Aiflow.Result = () => throw new InvalidOperationException("it is read once");
        await _bench.LookAsync();
        Assert.Single(Aiflow.Log);
    }

    [Theory]
    [InlineData(300, 300)]
    [InlineData(299, 299)] // the cut does not split a pair
    public void A_long_result_is_cut(int before, int length)
    {
        var run = new TaskRun { Number = 1 }.WithResult(new string('x', before) + "😀 and more");
        Assert.Equal(new string('x', length), run.Result);
    }

    [Fact]
    public async Task A_result_that_cannot_be_read_holds_nothing_up_and_is_read_later()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        await _bench.LookAtAsync(1, "09:00");
        Aiflow.Set(0, TaskState.Done);
        Aiflow.Result = () => throw new PluginException("the result cannot be read");
        await _bench.LookAtAsync(2, "09:00");
        await _bench.LookAsync();
        Assert.Equal(2, Aiflow.Tasks.Count);
        Assert.Equal((TaskState.Done, null), (Runs(id)[0].State, Runs(id)[0].Result));
        Assert.Single(Aiflow.Log, line => line.Contains("cannot be read", StringComparison.Ordinal)); // the same reason once

        Aiflow.Result = () => "late";
        await _bench.LookAsync();
        var runs = (await _bench.AskAsync("GET", $"records/{id}")).Json!["runs"]!.AsArray();
        Assert.Equal(["late"], runs.Select(r => (string?)r!["result"]).OfType<string>());
        Assert.Equal(["agent", "agent"], runs.Select((JsonNode? r) => (string?)r!["kind"]));
    }

    [Fact]
    public async Task A_finished_run_that_the_user_opened_again_gets_its_new_result()
    {
        var id = await _bench.AddAsync(Bench.AgentForm());
        await _bench.LookAtAsync(1, "09:00");
        foreach (var result in new[] { "first", "second" })
        {
            Aiflow.Result = () => result;
            Aiflow.Set(0, TaskState.Working);
            await _bench.LookAsync();
            Assert.Null(Runs(id)[0].Result);
            Aiflow.Set(0, TaskState.Done);
            await _bench.LookAsync();
            Assert.Equal(result, Runs(id)[0].Result);
        }
    }
}
