using Aiflow.Plugin;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;
using static RecurringTasks.Words;

namespace RecurringTasks;

/// <summary>What came of a start. <paramref name="Task"/>: the unfinished task that stands in the way.</summary>
internal sealed record Started(StartResult Result, TaskInfo? Task = null);

internal enum StartResult
{
    /// <summary>Its task is in the queue.</summary>
    Queued,

    /// <summary>aiflow did not take the task; the run is saved and tried again.</summary>
    Refused,

    /// <summary>It is not time, or the record has just changed or gone.</summary>
    Nothing,

    /// <summary>A task of the record is not finished.</summary>
    Unfinished,

    /// <summary>aiflow does not have the project.</summary>
    NoProject,

    /// <summary>A newer version of the plugin made the record.</summary>
    Unknown,
}

/// <summary>
/// Puts the tasks of the records into the queue. A run is saved before the call and gets its task after it, so after a crash
/// between the two its task is found by the key and is not queued again.
/// </summary>
internal sealed class Runner(RecordStore records, IProjects projects, ITasks tasks, ITaskQueue queue, IPluginLog log, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Late = TimeSpan.FromMinutes(5);

    // one start at a time: the page and the clock can want the same record. It can take minutes; no change of a record waits for it.
    private readonly SemaphoreSlim _starting = new(1);
    private readonly Dictionary<string, string> _failures = []; // the last one of each record that still fails

    public void Dispose() => _starting.Dispose();

    /// <summary>Looks at the clock until it is cancelled.</summary>
    public async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                await TryAsync(string.Empty, () => LookAsync(stopping), stopping).ConfigureAwait(false);
                await Task.Delay(Pause, clock, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>Reads the states of the unfinished tasks and starts what is due.</summary>
    public async Task LookAsync(CancellationToken cancellation)
    {
        TimeZoneInfo.ClearCachedData(); // the user can move to another zone
        await _starting.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            foreach (var record in records.All.Where(r => r.Since > now))
            {
                records.Update(record.Id, r => r with { Since = now }); // the clock went back
            }

            if (records.All.Count == 0)
            {
                return;
            }

            var known = await ProjectsAsync(cancellation).ConfigureAwait(false);
            await ReadStatesAsync(known, cancellation).ConfigureAwait(false);
            foreach (var record in records.All)
            {
                await TryAsync(record.Id, () => StartAsync(record.Id, manual: false, known, cancellation), cancellation).ConfigureAwait(false);
            }
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>"Run now". It does not move the schedule; when a run is waiting already, it is that run.</summary>
    public async Task<Started> RunNowAsync(string id, CancellationToken cancellation)
    {
        await _starting.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await StartAsync(id, manual: true, await ProjectsAsync(cancellation).ConfigureAwait(false), cancellation).ConfigureAwait(false);
        }
        finally
        {
            _starting.Release();
        }
    }

    private async Task<HashSet<string>> ProjectsAsync(CancellationToken cancellation) =>
        [.. (await projects.ListAsync(cancellation).ConfigureAwait(false)).Select(p => p.Id)];

    /// <summary>The unfinished tasks of all records, also those that the user opened again.</summary>
    private async Task<IReadOnlyList<TaskInfo>> UnfinishedAsync(CancellationToken cancellation)
    {
        var own = (await tasks.ListAsync(new TaskFilter { Own = true, Unfinished = true }, cancellation).ConfigureAwait(false)).Tasks;
        foreach (var task in own)
        {
            foreach (var record in records.All)
            {
                if (record.NumberOf(task) is { } number)
                {
                    var at = task.CreatedAt ?? clock.GetUtcNow();
                    Note(record.Id, new TaskRun { Number = number, Planned = at, At = at }, task);
                }
            }
        }

        return own;
    }

    private async Task ReadStatesAsync(HashSet<string> known, CancellationToken cancellation)
    {
        var unfinished = await UnfinishedAsync(cancellation).ConfigureAwait(false);
        foreach (var record in records.All)
        {
            foreach (var run in record.Runs.Where(r => r is { Task: not null, Ended: null } && known.Contains(r.Project!)
                && !unfinished.Any(t => (t.Project, t.Id) == (r.Project, r.Task))))
            {
                if (await tasks.GetAsync(run.Project!, run.Task!, cancellation).ConfigureAwait(false) is { } task)
                {
                    Note(record.Id, run, task);
                }
                else
                {
                    records.Update(record.Id, r => r.With(run with { State = TaskRun.NotFound, Ended = clock.GetUtcNow() }));
                }
            }
        }
    }

    /// <summary>Writes down the task of a run. The run can be gone: the user paused the record during the call.</summary>
    private void Note(string id, TaskRun run, TaskInfo task) =>
        records.Update(id, r => r.With((r.Runs.FirstOrDefault(one => one.Number == run.Number) ?? run).Of(task, clock.GetUtcNow())));

    private async Task<Started> StartAsync(string id, bool manual, HashSet<string> known, CancellationToken cancellation)
    {
        if (records.Find(id) is not { } record)
        {
            return new Started(StartResult.Nothing);
        }

        if (record.What != TaskRecord.Task)
        {
            return new Started(StartResult.Unknown);
        }

        var now = clock.GetUtcNow();
        var due = record.Due(now, clock.LocalTimeZone);
        var run = record.Pending;
        if (!manual && (run is null ? due is null : !run.Retries(now)))
        {
            return new Started(StartResult.Nothing);
        }

        if (!known.Contains(record.Project))
        {
            return new Started(StartResult.NoProject);
        }

        var saved = run is not null;
        run ??= new TaskRun
        {
            Number = record.Last + 1,
            Planned = due ?? now,
            Reason = due is null ? TaskRun.Manual : now - due > Late ? TaskRun.Missed : TaskRun.BySchedule,
            At = now,
        };

        // read right before the call: the user can have opened a finished task again
        var unfinished = await UnfinishedAsync(cancellation).ConfigureAwait(false);
        if (unfinished.FirstOrDefault(t => record.NumberOf(t) is not null) is { } open)
        {
            return record.NumberOf(open) == run.Number ? new Started(StartResult.Queued, open) : new Started(StartResult.Unfinished, open);
        }

        if (saved && await FindAsync(record.KeyOf(run), run.At, cancellation).ConfigureAwait(false) is { } found)
        {
            Note(id, run, found);
            return new Started(StartResult.Queued, found);
        }

        // The user can have changed, paused or deleted the record meanwhile. A run that waited for long takes over what came due since.
        var current = records.Update(id, r =>
            (saved && !r.Runs.Contains(run)) || r.Due(now, clock.LocalTimeZone) != due ? r
            : due is null ? r.With(run)
            : r.With(run) with { Since = now });
        return current?.Runs.Contains(run) == true
            ? await EnqueueAsync(current, run, cancellation).ConfigureAwait(false)
            : new Started(StartResult.Nothing);
    }

    private async Task<Started> EnqueueAsync(TaskRecord record, TaskRun run, CancellationToken cancellation)
    {
        try
        {
            var queued = await queue.EnqueueAsync(
                new NewTask { Project = record.Project, Key = record.KeyOf(run), Title = record.Name, Text = record.Text }, cancellation).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            var task = new TaskInfo { Project = queued.Project, Id = queued.Id, State = TaskState.Queued, CreatedAt = now, ChangedAt = now };
            Note(record.Id, run, task);
            log.Info(L($"{record.Name}: в очереди задача {queued.Id}", $"{record.Name}: the task {queued.Id} is in the queue"));
            return new Started(StartResult.Queued, task);
        }
        catch (PluginException e)
        {
            // With() only for a run that is still there: a pause has dropped it
            records.Update(record.Id, r => r.Runs.Contains(run)
                ? r.With(run with { Tries = run.Tries + 1, TriedAt = clock.GetUtcNow(), Error = e.Message })
                : r);
            log.Warning($"{record.Name}: {e.Message}");
            return new Started(StartResult.Refused);
        }
    }

    /// <summary>The own task with this key, also a finished one: aiflow gives only an unfinished one for a repeated key.</summary>
    private async Task<TaskInfo?> FindAsync(string key, DateTimeOffset at, CancellationToken cancellation)
    {
        var filter = new TaskFilter { Own = true, ChangedSince = at.AddHours(-1) }; // the clock can have been moved a little
        return (await tasks.ListAsync(filter, cancellation).ConfigureAwait(false)).Tasks.FirstOrDefault(t => t.QueuedBy?.Key == key);
    }

    /// <summary>A failure goes to the log, and the next look tries again. The same one is written once.</summary>
    /// <param name="id">The record, or empty for the look itself.</param>
    private async Task TryAsync(string id, Func<Task> work, CancellationToken cancellation)
    {
        try
        {
            await work().ConfigureAwait(false);
            _failures.Remove(id);
        }
#pragma warning disable CA1031 // whatever fails, the clock goes on
        catch (Exception e) when (!cancellation.IsCancellationRequested)
#pragma warning restore CA1031
        {
            if (_failures.GetValueOrDefault(id) != e.Message)
            {
                _failures[id] = e.Message;
                log.Error(id.Length == 0 ? e.Message : $"{records.Find(id)?.Name}: {e.Message}", e is PluginException ? null : e);
            }
        }
    }
}
