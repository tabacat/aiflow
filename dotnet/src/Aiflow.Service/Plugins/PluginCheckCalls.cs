using System.Diagnostics;
using Aiflow.Core;
using Aiflow.Plugin.Agents;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The checks of the runs in the processes of their plugins, by the manifest of the installed version. A plugin that starts or
/// starts again is waited for. When it stops during a check, the check is made once more; a second time it is broken.
/// </summary>
/// <param name="plugins">The installed plugins.</param>
/// <param name="manifest">The manifest of an installed plugin; null: it cannot be read now.</param>
/// <param name="runner">The runner of a plugin that is on, or null.</param>
/// <param name="wait">How long a plugin that starts is waited for; the time limit of the check does not count it.</param>
public sealed class PluginCheckCalls(Func<PluginsFile> plugins, Func<InstalledPlugin, PluginManifest?> manifest, Func<string, PluginRunner?> runner,
    TimeSpan wait) : IAgentChecks
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    /// <exception cref="AiflowError">The check is broken: the text says why.</exception>
    /// <exception cref="PluginCallException">The process could not take the call.</exception>
    public async Task<AgentCheckOutcome> CheckAsync(AgentCheckCall call, CancellationToken cancellation)
    {
        var project = PluginProject.Of(call.Root);
        var asked = new CheckCall
        {
            Check = call.Name,
            Phase = call.Result is null ? CheckPhase.Before : CheckPhase.After,
            Input = JsonRead.AsString(new Store(call.Root).Task(call.Task)?[TaskKeys.Text]) ?? string.Empty,
            Format = call.Run.Format,
            Result = call.Result,
            Context = new CheckContext
            {
                Project = project.Id,
                ProjectFolder = project.Root,
                Task = call.Task,
                WorkFolder = call.WorkFolder,
                Plugin = call.Run.Plugin,
                Agent = call.Run.Agent,
            },
        };
        CheckChannel? used = null;
        while (true)
        {
            var (check, channel) = await ReadyAsync(call.Run.Plugin, call.Name, used, cancellation).ConfigureAwait(false);
            try
            {
                return await channel.CallAsync(check, asked, cancellation).ConfigureAwait(false);
            }
            catch (PluginCallException e) when (e.Code == PluginCallException.Closed)
            {
                used = used is null ? channel : throw new AiflowError(L("плагин дважды остановился во время проверки", "the plugin stopped twice during the check"));
            }
        }
    }

    /// <summary>The check in the installed version and the way to it. Every round reads all of it again: an update can come between.</summary>
    /// <param name="used">The channel of a process that stopped.</param>
    private async Task<(PluginAgentCheck Check, CheckChannel Channel)> ReadyAsync(string id, string name, CheckChannel? used, CancellationToken cancellation)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var plugin = PluginAgentRuns.Working(plugins(), id, runner);
            if (!plugin.Rights.Contains(PluginRights.Agents))
            {
                throw new AiflowError(PluginRights.Refusal(PluginRights.Agents));
            }

            if (manifest(plugin) is { } installed)
            {
                var check = installed.Checks.FirstOrDefault(c => c.Name == name)
                    ?? throw new AiflowError(L($"у плагина {id} нет проверки {name}", $"the plugin {id} has no check {name}"));
                if (runner(id)?.Checks is { } channel && channel != used)
                {
                    return (check, channel);
                }
            }

            if (waited.Elapsed >= wait)
            {
                throw new AiflowError(L($"плагин {id} не запустился за {wait.TotalMinutes:0.#} мин.", $"the plugin {id} did not start in {wait.TotalMinutes:0.#} min"));
            }

            await Task.Delay(Poll, cancellation).ConfigureAwait(false);
        }
    }
}

/// <summary>The checks of a source that is there only at the first call.</summary>
internal sealed class LaterChecks(Func<IAgentChecks> checks) : IAgentChecks
{
    public Task<AgentCheckOutcome> CheckAsync(AgentCheckCall call, CancellationToken cancellation) => checks().CheckAsync(call, cancellation);
}
