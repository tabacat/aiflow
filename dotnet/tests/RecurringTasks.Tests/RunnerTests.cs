using Aiflow.Plugin;
using Aiflow.Plugin.Tasks;

namespace RecurringTasks.Tests;

public sealed class RunnerTests : IDisposable
{
    private readonly Bench _bench = new();

    private FakeAiflow Aiflow => _bench.Aiflow;

    public void Dispose() => _bench.Dispose();

    private IReadOnlyList<TaskRun> Runs(string id) => _bench.Records.Find(id)!.Runs;

    /// <summary>What <see cref="FakeAiflow.EnqueueAsync"/> answers from now on.</summary>
    private void Refuse(string? why) => Aiflow.Before = why is null ? null : () => throw new PluginLimitException(why);

    [Fact]
    public async Task A_due_record_queues_its_task_once()
    {
        var id = await _bench.AddAsync();
        await _bench.LookAtAsync(1, "08:59");
        Assert.Empty(Aiflow.Asked);

        await _bench.LookAtAsync(1, "09:00");
        await _bench.LookAtAsync(1, "09:01");

        var task = Assert.Single(Aiflow.Asked);
        Assert.Equal((Bench.Project, $"{id}-1", "Update the libraries", "Update them all."), (task.Project, task.Key, task.Title, task.Text));
        var run = Assert.Single(Runs(id));
        Assert.Equal((TaskRun.BySchedule, "task-1", TaskState.Queued), (run.Reason, run.Task, run.State));

        Aiflow.Set(0, TaskState.Merged, 17);
        await _bench.LookAtAsync(1, "12:00");
        Assert.Equal((TaskState.Merged, 17, _bench.Now.AddMinutes(-179)), (Runs(id)[0].State, Runs(id)[0].PullRequest, Runs(id)[0].Ended));
        await _bench.LookAtAsync(2, "09:00");
        Assert.Equal(2, Aiflow.Tasks.Count);
    }

    [Fact]
    public async Task Ten_missed_runs_give_one_task_also_after_a_restart()
    {
        var id = await _bench.AddAsync();
        _bench.Now = _bench.Now.AddDays(10);
        _bench.Start();
        await _bench.LookAsync();
        Assert.Equal(TaskRun.Missed, Assert.Single(Runs(id)).Reason);

        Aiflow.Set(0, TaskState.Done);
        await _bench.LookAsync();
        await _bench.LookAsync();
        Assert.Single(Aiflow.Tasks);
    }

    [Fact]
    public async Task What_comes_due_during_an_unfinished_task_runs_once_after_its_end()
    {
        await _bench.AddAsync();
        await _bench.LookAtAsync(1, "09:00");
        foreach (var state in new[] { TaskState.Working, TaskState.NeedsUser, "a state of a newer aiflow" })
        {
            Aiflow.Set(0, state);
            await _bench.LookAtAsync(5, "09:00");
        }

        Assert.Single(Aiflow.Tasks);
        Aiflow.Set(0, TaskState.Cancelled);
        await _bench.LookAtAsync(5, "10:00");
        Assert.Equal(2, Aiflow.Tasks.Count);
        Aiflow.Set(1, TaskState.Merged);
        await _bench.LookAtAsync(5, "11:00");
        Assert.Equal(2, Aiflow.Tasks.Count);
    }

    [Fact]
    public async Task A_finished_task_that_the_user_opened_again_holds_the_next_run()
    {
        var id = await _bench.AddAsync();
        await _bench.LookAtAsync(1, "09:00");
        Aiflow.Set(0, TaskState.Done);
        await _bench.LookAtAsync(1, "10:00");
        Aiflow.Set(0, TaskState.Working);

        await _bench.LookAtAsync(2, "09:00");

        Assert.Single(Aiflow.Tasks);
        Assert.Equal((TaskState.Working, null), (Runs(id)[0].State, Runs(id)[0].Ended));
    }

    /// <summary>The process ends after the call and before the save.</summary>
    [Theory]
    [InlineData(TaskState.Working)]
    [InlineData(TaskState.Merged)]
    public async Task After_a_crash_in_the_call_the_task_is_found_and_not_queued_again(string state)
    {
        var id = await _bench.AddAsync();
        Aiflow.After = () => throw new OperationCanceledException("the process ends");
        _bench.Now = _bench.Now.AddHours(1);
        await Assert.ThrowsAnyAsync<Exception>(() => _bench.Runner.RunNowAsync(id, default));
        Assert.Null(Assert.Single(Runs(id)).Task);

        Aiflow.After = null;
        Aiflow.Set(0, state);
        _bench.Start();
        await _bench.LookAtAsync(1, "09:30");

        Assert.Single(Aiflow.Tasks);
        var run = Assert.Single(Runs(id));
        Assert.Equal(("task-1", state), (run.Task, run.State));
    }

    /// <summary>The same with the file: the task is there, and the file cannot say so.</summary>
    [Fact]
    public async Task A_task_that_could_not_be_written_down_is_found_later()
    {
        var id = await _bench.AddAsync();
        var block = _bench.FilePath + ".new";
        Aiflow.After = () => Directory.CreateDirectory(block);
        await _bench.LookAtAsync(1, "09:00");
        Assert.Null(Assert.Single(Runs(id)).Task);

        Directory.Delete(block);
        await _bench.LookAtAsync(1, "09:01");
        Assert.Equal("task-1", Assert.Single(Runs(id)).Task);
        Assert.Single(Aiflow.Asked);
    }

    [Fact]
    public async Task Nothing_is_queued_when_the_file_cannot_be_written()
    {
        await _bench.AddAsync();
        var block = Directory.CreateDirectory(_bench.FilePath + ".new");
        await _bench.LookAtAsync(1, "09:00");
        await _bench.LookAtAsync(1, "09:01");
        Assert.Empty(Aiflow.Asked);
        Assert.Single(Aiflow.Log); // the same reason once

        block.Delete();
        await _bench.LookAtAsync(1, "09:02");
        Assert.Single(Aiflow.Tasks);
    }

    [Fact]
    public async Task A_pause_drops_what_was_missed_and_the_task_goes_on()
    {
        var id = await _bench.AddAsync();
        await _bench.LookAtAsync(1, "09:00");
        await _bench.AskAsync("POST", $"records/{id}/pause");
        Aiflow.Set(0, TaskState.Merged);
        await _bench.LookAtAsync(3, "10:00");
        Assert.Equal(TaskState.Merged, Runs(id)[0].State);

        await _bench.AskAsync("POST", $"records/{id}/resume");
        await _bench.LookAsync();
        Assert.Single(Aiflow.Tasks);
        await _bench.LookAtAsync(4, "09:00");
        Assert.Equal(2, Aiflow.Tasks.Count);
    }

    [Fact]
    public async Task A_pause_during_the_call_does_not_lose_the_task()
    {
        var id = await _bench.AddAsync();
        Aiflow.After = () => _bench.AskAsync("POST", $"records/{id}/pause").Wait();
        await _bench.LookAtAsync(1, "09:00");
        Assert.Equal((1, "task-1"), (Assert.Single(Runs(id)).Number, Runs(id)[0].Task));

        Refuse("busy");
        Aiflow.Set(0, TaskState.Done);
        await _bench.AskAsync("POST", $"records/{id}/run");
        await _bench.AskAsync("POST", $"records/{id}/pause"); // paused already
        await _bench.AskAsync("POST", $"records/{id}/resume");
        await _bench.AskAsync("POST", $"records/{id}/pause");
        Assert.Single(Runs(id)); // the refused run is dropped, and its number is not used again
        Refuse(null);
        Aiflow.After = null;
        await _bench.AskAsync("POST", $"records/{id}/run");
        Assert.Equal($"{id}-3", Aiflow.Asked[^1].Key);
    }

    [Fact]
    public async Task A_new_schedule_counts_from_now_and_the_same_one_does_not()
    {
        var id = await _bench.AddAsync();
        _bench.Now = _bench.Now.AddHours(2);
        await _bench.AskAsync("PUT", $"records/{id}", Bench.Form("0  7 * * *"));
        await _bench.LookAsync();
        Assert.Empty(Aiflow.Tasks);

        _bench.Now = _bench.Now.AddDays(1);
        await _bench.AskAsync("PUT", $"records/{id}", Bench.Form("0 7 * * *", "Another title"));
        await _bench.LookAsync();
        Assert.Equal("Another title", Assert.Single(Aiflow.Tasks).Title);
    }

    [Fact]
    public async Task A_clock_that_went_back_counts_from_now()
    {
        await _bench.AddAsync();
        await _bench.LookAtAsync(20, "09:00");
        Aiflow.Set(0, TaskState.Done);
        await _bench.LookAtAsync(2, "10:00");
        Assert.Single(Aiflow.Tasks);
        await _bench.LookAtAsync(3, "09:00");
        Assert.Equal(2, Aiflow.Tasks.Count);
    }

    [Fact]
    public async Task A_refused_task_is_tried_again_after_1_2_5_and_15_minutes()
    {
        var id = await _bench.AddAsync();
        Refuse("at most 10 tasks are allowed");
        var tries = new List<double>();
        await _bench.LookAtAsync(1, "09:00");
        for (var (began, last) = (_bench.Now, 1); _bench.Now < began.AddMinutes(45); _bench.Now = _bench.Now.AddSeconds(20))
        {
            await _bench.LookAsync();
            if (Aiflow.Asked.Count > last)
            {
                last = Aiflow.Asked.Count;
                tries.Add((_bench.Now - began).TotalMinutes);
            }
        }

        Assert.Equal([1, 3, 8, 23, 38], tries);
        Assert.Equal("at most 10 tasks are allowed", Assert.Single(Runs(id)).Error);
        Assert.Single(Aiflow.Asked.Select(t => t.Key).Distinct());

        // the next days come and go meanwhile: it is still one task
        Refuse(null);
        await _bench.LookAtAsync(4, "10:00");
        Assert.Null(Assert.Single(Runs(id)).Error);
        Aiflow.Set(0, TaskState.Done);
        await _bench.LookAtAsync(4, "10:30");
        Assert.Single(Aiflow.Tasks);
    }

    [Fact]
    public async Task A_run_waits_for_its_project()
    {
        var id = await _bench.AddAsync();
        Aiflow.Known.Clear();
        await _bench.LookAtAsync(1, "09:00");
        Assert.Empty(Runs(id));

        Aiflow.Known.Add(Bench.Project);
        await _bench.LookAtAsync(1, "09:30");
        Assert.Equal(TaskRun.Missed, Assert.Single(Runs(id)).Reason);

        Aiflow.Known.Clear(); // the state of the task is not known, and that is no failure
        await _bench.LookAtAsync(1, "10:00");
        Assert.Null(Runs(id)[0].Ended);
        Assert.Empty(Aiflow.Log.Skip(1));
    }

    [Fact]
    public async Task A_task_that_is_gone_holds_nothing_up()
    {
        var id = await _bench.AddAsync();
        await _bench.LookAtAsync(1, "09:00");
        Aiflow.Tasks.Clear();
        await _bench.LookAtAsync(2, "09:00");
        Assert.Equal([TaskRun.NotFound, TaskState.Queued], Runs(id).Select(r => r.State));
    }

    [Fact]
    public async Task A_record_that_is_deleted_during_the_call_stays_away()
    {
        var id = await _bench.AddAsync();
        Aiflow.After = () => _bench.AskAsync("DELETE", $"records/{id}").Wait();
        await _bench.LookAtAsync(1, "09:00");
        await _bench.LookAtAsync(2, "09:00");
        Assert.Empty(_bench.Records.All);
        Assert.Single(Aiflow.Tasks);
    }

    [Fact]
    public async Task The_history_keeps_50_runs()
    {
        var id = await _bench.AddAsync("0 * * * *");
        for (var i = 0; i < 53; i++)
        {
            _bench.Now = _bench.Now.AddHours(1);
            await _bench.LookAsync();
            Aiflow.Set(i, TaskState.Done);
        }

        Assert.Equal(Enumerable.Range(4, 50), Runs(id).Select(r => r.Number));
    }

    [Fact]
    public async Task A_failed_record_does_not_stop_the_others()
    {
        await _bench.AddAsync();
        await _bench.AddAsync();
        Aiflow.Before = () =>
        {
            Aiflow.Before = null;
            throw new InvalidOperationException("the pipe is broken");
        };
        await _bench.LookAtAsync(1, "09:00");
        Assert.Single(Aiflow.Tasks);
        await _bench.LookAtAsync(1, "09:01");
        Assert.Equal(2, Aiflow.Tasks.Count);
    }
}
