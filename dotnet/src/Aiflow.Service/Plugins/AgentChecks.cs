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
    private readonly Dictionary<(string Project, string Task, long N), (CancellationTokenSource Stop, Task Work)> _running = [];
    private bool _disposed;

    /// <summary>After a pass of the project: starts what is asked and does not run yet, cancels what is not asked any more.</summary>
    public void Look(Store store)
    {
        try
        {
            var project = PanelLinks.ProjectKey(store.Root);
            var asked = store.Tasks().Where(t => Asked(t) is not null).ToDictionary(t => (project, JsonRead.Str(t["id"]), Asked(t)!.Value));
            var paused = TaskStates.QueuePauses(store.Queue()["pauses"] as JsonObject).Count > 0;
            lock (_gate)
            {
                foreach (var (key, check) in _running.Where(r => r.Key.Project == project && !asked.ContainsKey(r.Key)))
                {
                    check.Stop.Cancel();
                }

                foreach (var (key, task) in asked)
                {
                    if (!_disposed && !paused && !JsonRead.Truthy(task[TaskKeys.Hold]) && !_running.ContainsKey(key)
                        && AgentRunFiles.Of(store, key.Item2).Check(key.Value) is null)
                    {
                        var stop = new CancellationTokenSource();
                        var phase = JsonRead.Str(task[TaskKeys.AgentRun]!["check"]!["phase"]);
                        _running[key] = (stop, Task.Run(() => RunAsync(store, key, phase, stop), CancellationToken.None));
                    }
                }
            }
        }
        catch (Exception e) when (e is AiflowError or IOException or UnauthorizedAccessException)
        {
            log($"agent checks: {e.Message}");
        }
    }

    public void Dispose()
    {
        Task[] work;
        lock (_gate)
        {
            _disposed = true;
            foreach (var (stop, _) in _running.Values)
            {
                stop.Cancel();
            }

            work = [.. _running.Values.Select(r => r.Work)];
        }

        Task.WaitAll(work, TimeSpan.FromSeconds(5)); // a check that does not listen must not hold the end of the service
    }

    // the number of the check that the task waits for
    private static long? Asked(JsonObject? t) => t is not null && JsonRead.AsString(t[TaskKeys.State]) == TaskStates.AgentChecking
        ? JsonRead.Int(((t[TaskKeys.AgentRun] as JsonObject)?["check"] as JsonObject)?["n"]) : null;

    private async Task RunAsync(Store store, (string Project, string Task, long N) key, string phase, CancellationTokenSource stop)
    {
        var written = false;
        try
        {
            var files = AgentRunFiles.Of(store, key.Task);
            var outcome = Known(files, key.N) ?? await OutcomeAsync(store, key.Task, files, phase, stop.Token).ConfigureAwait(false);
            if (!stop.IsCancellationRequested && Asked(store.Task(key.Task)) == key.N)
            {
                Write(files, key.N, phase, outcome);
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
                _running.Remove(key);
                stop.Dispose();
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
