using Aiflow.Plugin;
using Aiflow.Plugin.Agents.Shared;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Tab;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;

namespace RecurringTasks;

/// <summary>
/// Puts tasks into the queue and starts agents of plugins by a schedule. The parts: <see cref="Schedule"/> (when), <see cref="RecordStore"/> (the file),
/// <see cref="Runner"/> (the clock and the queue), <see cref="Requests"/> (the page in <c>tab/</c>).
/// </summary>
public sealed class RecurringTasksPlugin : IAppPlugin
{
    private Runner? _runner;
    private Task _work = Task.CompletedTask;

    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        Words.Russian = context.Language == "ru";
        var projects = context.Api<IProjects>();
        var records = new RecordStore(context.DataFolder);
        var agents = context.Api<ISharedAgents>();
        _runner = new Runner(records, projects, context.Api<ITasks>(), context.Api<ITaskQueue>(), agents, context.Log, TimeProvider.System);
        context.Api<ITab>().OnRequest(new Requests(records, _runner, projects, agents, TimeProvider.System).AnswerAsync);
        _work = Task.Run(() => _runner.RunAsync(stopping), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        _runner?.Dispose();
    }
}
