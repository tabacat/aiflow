using System.Text.Json.Nodes;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>One check of a run of a plugin agent.</summary>
/// <param name="Name">The name of the check in the plugin.</param>
/// <param name="WorkFolder">The working copy of the task; before the first session: the folder of the project.</param>
/// <param name="Result">The file with the result; null: a check before the work.</param>
public sealed record AgentCheckCall(string Root, string Task, AgentRun Run, string Name, string WorkFolder, string? Result);

/// <summary>Calls a check of a plugin. An exception is a broken check.</summary>
public interface IAgentChecks
{
    Task<AgentCheckOutcome> CheckAsync(AgentCheckCall call, CancellationToken cancellation);
}

/// <summary>This aiflow does not call the checks of plugins yet.</summary>
public sealed class NoAgentChecks : IAgentChecks
{
    public Task<AgentCheckOutcome> CheckAsync(AgentCheckCall call, CancellationToken cancellation) => Task.FromResult(new AgentCheckOutcome(
        AgentCheckOutcome.Broken, L($"эта версия aiflow не умеет вызывать проверку {call.Name}", $"this version of aiflow cannot call the check {call.Name}")));
}

/// <summary>
/// The checks that the queue asks for (<c>agent_run.check</c> of a task in <see cref="TaskStates.AgentChecking"/>), run
/// outside its pass and its lock. What runs now is only in memory: after a restart a check without an outcome runs again.
/// </summary>
/// <param name="hurry">Asks for a pass of the project: the outcome is there.</param>
public sealed class AgentChecks(IAgentChecks checks, Action<string> hurry, Action<string> log, TimeProvider? clock = null) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Project, string Task, Request Check), (CancellationTokenSource Stop, Task Work)> _running = [];
    private bool _disposed;

    // The check that a task waits for. The time tells apart two runs: a new task with the id of an old one counts from 1 again.
    private readonly record struct Request(long N, string Phase, string At);

    /// <summary>After a pass of the project: starts what is asked and does not run yet, cancels what is not asked any more.</summary>
    public void Look(Store store)
    {
        try
        {
            var project = PanelLinks.ProjectKey(store.Root);
            var asked = store.Tasks().Where(t => Asked(t) is not null).ToDictionary(t => (project, JsonRead.Str(t["id"]), Asked(t)!.Value));
            var paused = TaskStates.QueuePauses(store.Queue()["pauses"] as JsonObject).Count > 0;
            CancellationTokenSource[] stale;
            lock (_gate)
            {
                stale = [.. _running.Where(r => r.Key.Project == project && !asked.ContainsKey(r.Key)).Select(r => r.Value.Stop)];
                foreach (var (key, task) in asked)
                {
                    if (!_disposed && !paused && !JsonRead.Truthy(task[TaskKeys.Hold]) && !_running.ContainsKey(key)
                        && AgentRunFiles.Of(store, key.Item2).Check(key.Value.N) is null)
                    {
                        var stop = new CancellationTokenSource();
                        _running[key] = (stop, Task.Run(() => RunAsync(store, key, stop), CancellationToken.None));
                    }
                }
            }

            Cancel(stale);
        }
        catch (Exception e) when (e is AiflowError or IOException or UnauthorizedAccessException)
        {
            log($"agent checks: {e.Message}");
        }
    }

    public void Dispose()
    {
        (CancellationTokenSource Stop, Task Work)[] running;
        lock (_gate)
        {
            _disposed = true;
            running = [.. _running.Values];
        }

        Cancel(running.Select(r => r.Stop));
        Task.WaitAll([.. running.Select(r => r.Work)], TimeSpan.FromSeconds(5)); // a check that does not listen must not hold the end of the service
    }

    // Outside the lock and not on this thread: what a plugin does on a cancel can end the check at once, and that needs the lock.
    private static void Cancel(IEnumerable<CancellationTokenSource> stops)
    {
        foreach (var stop in stops)
        {
            _ = stop.CancelAsync();
        }
    }

    private static Request? Asked(JsonObject? t) => t is not null && JsonRead.AsString(t[TaskKeys.State]) == TaskStates.AgentChecking
        && (t[TaskKeys.AgentRun] as JsonObject)?["check"] is JsonObject check && JsonRead.Int(check["n"]) is { } n
            ? new Request(n, JsonRead.AsString(check["phase"]) ?? string.Empty, JsonRead.AsString(check["at"]) ?? string.Empty) : null;

    private async Task RunAsync(Store store, (string Project, string Task, Request Check) key, CancellationTokenSource stop)
    {
        var written = false;
        var (n, phase, _) = key.Check;
        try
        {
            var files = AgentRunFiles.Of(store, key.Task);
            var outcome = Known(files, n) ?? await OutcomeAsync(store, key.Task, files, phase, stop.Token).ConfigureAwait(false);
            if (!stop.IsCancellationRequested && Asked(store.Task(key.Task)) == key.Check)
            {
                Write(files, n, phase, outcome);
                written = true;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // the work is not awaited: without a line in the log the task would stand with no trace
        catch (Exception e)
#pragma warning restore CA1031
        {
            log($"{key.Task}: agent check: {e.Message}"); // the next pass tries again
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(key); // the source is not disposed: a cancel can be on its way, and without a timer it holds nothing
            }
        }

        if (written)
        {
            hurry(store.Root);
        }
    }

    // the names in their order, up to the first that does not pass
    private async Task<AgentCheckOutcome> OutcomeAsync(Store store, string task, AgentRunFiles files, string phase, CancellationToken stop)
    {
        if (files.Run() is not { } run)
        {
            return new AgentCheckOutcome(AgentCheckOutcome.Broken, L("файлы запуска агента повреждены", "the files of the agent run are damaged"));
        }

        var after = phase == AgentCheckOutcome.After;
        var copy = Path.Combine(store.Root, ".claude", "worktrees", task);
        var result = after ? Path.Combine(store.Runs, task, AgentRunFiles.ResultName(run.Format)) : null;
        foreach (var name in after ? run.After : run.Before)
        {
            AgentCheckOutcome outcome;
            try
            {
                outcome = await checks.CheckAsync(new AgentCheckCall(store.Root, task, run, name, Directory.Exists(copy) ? copy : store.Root, result), stop)
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // whatever a plugin does, the task gets an outcome
            catch (Exception e) when (!stop.IsCancellationRequested)
#pragma warning restore CA1031
            {
                outcome = new AgentCheckOutcome(AgentCheckOutcome.Broken, L($"проверка {name} не сработала: {e.Message}", $"the check {name} did not work: {e.Message}"));
            }

            if (outcome.Outcome != AgentCheckOutcome.Passed)
            {
                return outcome;
            }
        }

        return new AgentCheckOutcome(AgentCheckOutcome.Passed);
    }

    // the service stopped between the failure and the outcome: the check was made, and its result is not accepted any more
    private static AgentCheckOutcome? Known(AgentRunFiles files, long n) =>
        (files.State()["failed"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(f => JsonRead.Int(f["n"]) == n) is { } failure
            ? new AgentCheckOutcome(AgentCheckOutcome.Refused, JsonRead.AsString(failure["reason"]) ?? string.Empty) : null;

    private void Write(AgentRunFiles files, long n, string phase, AgentCheckOutcome outcome)
    {
        var at = Time.Iso(clock);
        if (phase == AgentCheckOutcome.After && outcome.Outcome == AgentCheckOutcome.Refused && Known(files, n) is null)
        {
            files.Change(state =>
            {
                ((JsonArray)state["failed"]!).Add(new JsonObject { ["at"] = at, ["kind"] = "check", ["reason"] = outcome.Reason, ["n"] = n });
                state["accepted"] = null;
                return true;
            });
        }

        files.WriteCheck(n, phase, outcome, at);
    }
}
