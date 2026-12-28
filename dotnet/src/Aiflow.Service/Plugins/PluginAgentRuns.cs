using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Plugin.Agents;
using Aiflow.PluginHost;
using Aiflow.Queue;
using Aiflow.Service.CliTools;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>What of an agent the user has not agreed to: that it may write, and tools of other plugins.</summary>
internal sealed record AgentNews(bool Write, IReadOnlyList<string> Tools)
{
    public bool Any => Write || Tools.Count > 0;

    /// <param name="accepted">What the user agreed to for the agent with this name; null: nothing.</param>
    public static AgentNews Of(PluginAgent agent, AcceptedAgent? accepted) => new(
        agent.Access == AgentAccess.Write && accepted?.Access != AgentAccess.Write,
        [.. agent.ForeignTools.Except(accepted?.Tools ?? [], StringComparer.Ordinal)]);
}

/// <summary>What the start of a run needs of the installed plugins.</summary>
/// <param name="Plugins">The installed plugins.</param>
/// <param name="Manifest">The manifest of an installed plugin; null: it cannot be read.</param>
/// <param name="Folder">The folder of its package.</param>
/// <param name="Runner">The runner of a plugin that is on, or null.</param>
/// <param name="CliState">The state of a CLI, one of <see cref="CliStates"/>. It can take seconds.</param>
internal sealed record AgentSources(Func<PluginsFile> Plugins, Func<InstalledPlugin, PluginManifest?> Manifest, Func<InstalledPlugin, string> Folder,
    Func<string, PluginRunner?> Runner, Func<CliToolSpec, string> CliState);

/// <summary>The runs of the agents that the plugins start.</summary>
internal sealed class PluginAgentRuns(PluginTasks tasks, PluginAccess access, AgentSources sources, TimeProvider clock)
{
    private const int MaxInput = 100_000;

    /// <summary>Queues a run of an agent of the plugin, or finds the unfinished task or run with its key.</summary>
    /// <param name="name">The name of the plugin, for the event of the queue.</param>
    /// <param name="limit">The largest number of unfinished tasks at the moment of the call.</param>
    /// <exception cref="PluginCallException">A field is wrong, the limit is reached, or the run could not work. Nothing is queued.</exception>
    public async Task<QueuedRun> RunAsync(string plugin, string name, NewRun run, Func<int> limit, CancellationToken cancellation)
    {
        var input = run.Input ?? string.Empty;
        var title = PluginTasks.TitleOf(run.Title);
        if (title.Length == 0 || input.Length > MaxInput)
        {
            throw PluginAccess.Failed(L($"запуску нужны название и вход до {MaxInput} знаков", $"a run needs a title and an input up to {MaxInput} characters"));
        }

        var queued = await tasks.QueueAsync(plugin, name, run.Key, run.Project, limit, store =>
        {
            var intake = Ready(plugin, run.Agent, run.Tools); // not under the lock of the queue: it asks the CLIs
            return (() => TaskIntake.AgentTask(QueueIntake.TaskIdFor(store, title), title, input, intake.Run, clock), intake);
        }, cancellation).ConfigureAwait(false);
        return new QueuedRun { Project = queued.Project, Id = queued.Id, Created = queued.Created };
    }

    /// <summary>A run that <paramref name="plugin"/> started; null: the task is not one.</summary>
    /// <exception cref="PluginCallException">There is no such project.</exception>
    public RunInfo? Get(string plugin, string? project, string? id)
    {
        var store = new Store(access.Project(project).Root, clock);
        if (id is null || !TaskStates.IsTaskFolder(id) || store.Task(id) is not { } task || !TaskStates.IsAgent(task)
            || PluginTasks.OriginOf(task) is not { } origin || origin.Plugin != plugin)
        {
            return null;
        }

        var files = AgentRunFiles.Of(store, id);
        var run = files.Run(); // null: damaged files, and the task says so
        var state = PluginStates.Of(JsonRead.AsString(task[TaskKeys.State]));
        return new RunInfo
        {
            Agent = run?.Agent ?? string.Empty,
            Key = origin.Key,
            Title = JsonRead.AsString(task[TaskKeys.Title]) ?? string.Empty,
            State = state,
            Format = run?.Format ?? string.Empty,
            Result = state == RunState.Done && run is not null ? files.Result(run.Format) : null,
            Attempts = files.Attempts(),
            StopReason = state == RunState.NeedsUser ? JsonRead.AsString(task[TaskKeys.HumanReason]) : null,
        };
    }

    /// <summary>
    /// Whether an agent could work now, and what its run would be: no queue, no key, no limit. It does not ask who starts it.
    /// </summary>
    /// <param name="owner">The plugin that has the agent.</param>
    /// <param name="only">The tools to leave, named as in the manifest; null: all.</param>
    /// <exception cref="AiflowError">It could not: the text says why.</exception>
    public AgentIntake Ready(string owner, string? agent, IReadOnlyList<string>? only)
    {
        var file = sources.Plugins();
        var plugin = Working(file, owner, sources.Runner);
        if (!plugin.Rights.Contains(PluginRights.Agents))
        {
            throw new AiflowError(PluginRights.Refusal(PluginRights.Agents));
        }

        var manifest = Read(plugin);
        var found = manifest.Agents.FirstOrDefault(a => a.Name == agent)
            ?? throw new AiflowError(L($"у плагина {owner} нет агента {agent}", $"the plugin {owner} has no agent {agent}"));
        if (only?.FirstOrDefault(t => !found.Tools.Contains(t)) is { } unknown)
        {
            throw new AiflowError(L($"у агента {agent} нет инструмента {unknown}", $"the agent {agent} has no tool {unknown}"));
        }

        List<string> names = [.. found.Tools.Where(t => only?.Contains(t) != false)];
        var news = AgentNews.Of(found, plugin.Agents.GetValueOrDefault(found.Name));
        if (news.Write)
        {
            throw new AiflowError(L($"пользователь не давал согласия на то, что агент {agent} пишет", $"the user has not agreed that the agent {agent} writes"));
        }

        if (news.Tools.FirstOrDefault(names.Contains) is { } strange)
        {
            throw new AiflowError(L($"пользователь не давал агенту {agent} инструмент {strange}", $"the user has not agreed to the tool {strange} of the agent {agent}"));
        }

        List<(string Plugin, PluginTool Tool)> tools = [.. names.Select(n => ToolOf(file, plugin, found, n))];
        var called = AgentRun.Names(owner, tools.Select(t => (t.Plugin, t.Tool.Name)));
        var cli = plugin.RunsOn.GetValueOrDefault(found.Name) is { } chosen ? Chosen(found, chosen) : CliFor(found);
        var folder = sources.Folder(plugin);
        return new AgentIntake(new AgentRun
        {
            Plugin = owner,
            Agent = found.Name,
            Access = found.Access,
            Tools = [.. tools.Select((t, i) => new AgentRunTool(called[i], t.Plugin, t.Tool.Name, t.Tool.Description, t.Tool.Input, t.Tool.Timeout))],
            Before = found.Before,
            After = found.After,
            Format = found.Format,
            Cli = cli.Cli,
            Model = cli.Model,
            Effort = cli.Effort,
            Attempts = found.Attempts,
            TimeoutMinutes = found.TimeoutMinutes,
        }, found.ReadInstructions(folder), found.ReadSchema(folder));
    }

    /// <summary>
    /// The installed plugin with this id when it runs or is about to: one that starts, also again, counts. Between two versions
    /// it has no runner for a moment.
    /// </summary>
    /// <exception cref="AiflowError">It is not installed, off, not compatible or stopped after failures.</exception>
    public static InstalledPlugin Working(PluginsFile file, string id, Func<string, PluginRunner?> runner)
    {
        var plugin = file.Find(id) ?? throw new AiflowError(L($"плагин {id} не установлен", $"the plugin {id} is not installed"));
        if (!plugin.Enabled)
        {
            throw new AiflowError(L($"плагин {id} выключен", $"the plugin {id} is off"));
        }

        if (plugin.Api.Problem(PluginApi.Current) is { } old)
        {
            throw new AiflowError($"{id}: {old}");
        }

        return runner(id) is { State: PluginRunner.Failed } failed
            ? throw new AiflowError(L($"плагин {id} остановлен после сбоев: {failed.Error}", $"the plugin {id} is stopped after failures: {failed.Error}"))
            : plugin;
    }

    private PluginManifest Read(InstalledPlugin plugin) =>
        sources.Manifest(plugin) ?? throw new AiflowError(L($"пакет плагина {plugin.Id} не читается", $"the package of the plugin {plugin.Id} cannot be read"));

    private (string Plugin, PluginTool Tool) ToolOf(PluginsFile file, InstalledPlugin owner, PluginAgent agent, string entry)
    {
        var (id, name) = PluginAgent.ToolOf(entry, owner.Id);
        var plugin = id == owner.Id ? owner : Working(file, id, sources.Runner);
        var tool = (plugin.Rights.Contains(PluginRights.AgentsTools) ? Read(plugin).Tools : []).FirstOrDefault(t => t.Name == name)
            ?? throw new AiflowError(L($"у плагина {id} нет инструмента {name}", $"the plugin {id} has no tool {name}"));
        if (plugin != owner && !tool.Shared)
        {
            throw new AiflowError(L($"инструмент {name} плагина {id} закрыт для других плагинов", $"the tool {name} of the plugin {id} is not open to other plugins"));
        }

        return tool.Write && agent.Access == AgentAccess.Read
            ? throw new AiflowError(L($"инструмент {name} плагина {id} меняет данные, а агент {agent.Name} только читает",
                $"the tool {name} of the plugin {id} changes data, and the agent {agent.Name} only reads"))
            : (id, tool);
    }

    // the first entry that can work; the state of a CLI is asked only when the others before it did not fit
    private PluginAgentCli CliFor(PluginAgent agent)
    {
        List<string> reasons = [];
        foreach (var entry in agent.RunsOn)
        {
            if (Problem(entry, agent) is not { } reason)
            {
                return entry;
            }

            reasons.Add($"{NameOf(entry)}: {reason}");
        }

        throw new AiflowError(L($"агенту {agent.Name} не на чем работать. ", $"the agent {agent.Name} has nothing to run on. ") + string.Join("; ", reasons));
    }

    // no other CLI in its place: the user decided who works and who is paid
    private PluginAgentCli Chosen(PluginAgent agent, PluginAgentCli chosen)
    {
        string? reason;
        try
        {
            chosen = PluginAgentCli.Of(chosen.Json()); // another aiflow may have written it
            reason = Problem(chosen, agent);
        }
        catch (AiflowError e)
        {
            reason = e.Message;
        }

        return reason is null ? chosen : throw new AiflowError(L(
            $"для агента {agent.Name} пользователь выбрал {NameOf(chosen)}, а он не может работать: {reason}",
            $"the user chose {NameOf(chosen)} for the agent {agent.Name}, and it cannot work: {reason}"));
    }

    private string? Problem(PluginAgentCli entry, PluginAgent agent) => AgentAccess.Refusal(entry.Cli, agent.Access)
        ?? (sources.CliState(CliCatalog.Find(entry.Cli)!) is var state && state != CliStates.Ok ? CliDetector.Why(state) : null);

    private static string NameOf(PluginAgentCli entry) => CliCatalog.Find(entry.Cli)?.Name ?? entry.Cli;
}
