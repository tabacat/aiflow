using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Agents;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>For whom a tool is called: an agent of <paramref name="Plugin"/>. <paramref name="ReadOnly"/>: it may change nothing.</summary>
public sealed record ToolCaller(string Plugin, string Agent, bool ReadOnly);

/// <summary>
/// The calls of the tools of the installed plugins. Who may call a tool and what it does comes from the manifest of the
/// installed version and is checked on each call; the process of the plugin is not asked.
/// </summary>
/// <param name="plugins">The installed plugins.</param>
/// <param name="tools">The declared tools of an installed plugin.</param>
/// <param name="runner">The runner of a plugin that is on, or null.</param>
public sealed class PluginToolCalls(Func<PluginsFile> plugins, Func<InstalledPlugin, IReadOnlyList<PluginTool>> tools, Func<string, PluginRunner?> runner)
{
    /// <summary>Calls a tool. A refusal and every failure of the plugin are an error in the answer.</summary>
    /// <param name="arguments">A JSON object; null: no arguments.</param>
    /// <param name="context">The project, the task and the folder of the work; the caller is put into it here.</param>
    /// <exception cref="OperationCanceledException">Nobody waits any more; the tool goes on up to its time limit.</exception>
    public async Task<ToolResult> CallAsync(string plugin, string tool, JsonNode? arguments, ToolCaller caller, ToolContext context,
        CancellationToken cancellation = default)
    {
        try
        {
            var installed = plugins().Find(plugin) ?? throw new AiflowError(L($"плагин {plugin} не установлен", $"the plugin {plugin} is not installed"));
            var found = tools(installed).FirstOrDefault(t => t.Name == tool)
                ?? throw new AiflowError(L($"у плагина {plugin} нет инструмента {tool}", $"the plugin {plugin} has no tool {tool}"));
            if (!found.Shared && caller.Plugin != plugin)
            {
                throw new AiflowError(L($"инструмент {tool} плагина {plugin} закрыт для других плагинов", $"the tool {tool} of the plugin {plugin} is not open to other plugins"));
            }

            if (found.Write && caller.ReadOnly)
            {
                throw new AiflowError(L($"инструмент {tool} меняет данные, а агент {caller.Agent} может только читать",
                    $"the tool {tool} changes data, and the agent {caller.Agent} may only read"));
            }

            var call = new ToolCall
            {
                Tool = tool,
                Input = PluginTool.Arguments(arguments),
                Context = context with { Plugin = caller.Plugin, Agent = caller.Agent },
            };
            if (!installed.Enabled)
            {
                throw new AiflowError(L($"плагин {plugin} выключен", $"the plugin {plugin} is off"));
            }

            return runner(plugin)?.Tools is { } channel
                ? await channel.CallAsync(found, call, cancellation).ConfigureAwait(false)
                : throw new AiflowError(L($"плагин {plugin} не работает", $"the plugin {plugin} does not run"));
        }
        catch (AiflowError e)
        {
            return ToolResult.Fail(e.Message);
        }
    }
}

/// <summary>The way to the tools of one running process.</summary>
public sealed class ToolChannel(PluginConnection connection)
{
    private readonly LimitedCalls _calls = new(connection, "tool", PluginTool.Parallel);

    /// <summary>Calls a tool without a look at who may; every failure is an error in the answer.</summary>
    public async Task<ToolResult> CallAsync(PluginTool tool, ToolCall call, CancellationToken cancellation)
    {
        try
        {
            return PluginJson.To<ToolResult>(await _calls.CallAsync(PluginJson.Of(call), TimeSpan.FromSeconds(tool.Timeout), cancellation).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            return ToolResult.Fail(tool.TimedOut);
        }
        catch (PluginCallException e)
        {
            return ToolResult.Fail(e.Code == PluginCallException.Closed
                ? L("плагин остановился во время вызова; вызов не повторён", "the plugin stopped during the call; the call was not repeated")
                : e.Message);
        }
    }
}

/// <summary>The way to the checks of one running process, beside its tools: long calls of tools take no place of a check.</summary>
public sealed class CheckChannel(PluginConnection connection)
{
    private readonly LimitedCalls _calls = new(connection, "check", PluginAgentCheck.Parallel);

    /// <summary>Runs a check.</summary>
    /// <exception cref="PluginCallException">There is no outcome; <see cref="PluginCallException.Closed"/>: the plugin stopped during the check.</exception>
    public async Task<AgentCheckOutcome> CallAsync(PluginAgentCheck check, CheckCall call, CancellationToken cancellation)
    {
        try
        {
            return PluginJson.To<AgentCheckOutcome>(await _calls.CallAsync(PluginJson.Of(call), TimeSpan.FromSeconds(check.Timeout), cancellation).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            return new AgentCheckOutcome(AgentCheckOutcome.Broken, check.TimedOut);
        }
    }
}

/// <summary>The way to <c>cli.*</c> RPC methods of one running CLI plugin process.</summary>
public sealed class CliChannel(PluginConnection connection)
{
    /// <summary>Calls a <c>cli.*</c> method on the running plugin host.</summary>
    public async Task<JsonObject?> CallAsync(string method, JsonObject? payload, CancellationToken cancellation)
    {
        var result = await connection.CallAsync(method, payload ?? [], cancellation).ConfigureAwait(false);
        return result as JsonObject;
    }
}

/// <summary>
/// The calls of one method of a running process. Not more than <paramref name="parallel"/> are in the channel: the others wait
/// here, so a ping never waits behind them.
/// </summary>
internal sealed class LimitedCalls(PluginConnection connection, string method, int parallel)
{
    /// <summary>The process keeps the time limit itself; so much later the caller does not wait for it any more.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _places = new(parallel);

    /// <exception cref="TimeoutException">The time limit is over.</exception>
    /// <exception cref="PluginCallException">The call failed, or the plugin stopped.</exception>
    public async Task<JsonNode?> CallAsync(JsonObject call, TimeSpan limit, CancellationToken cancellation)
    {
        var watch = Stopwatch.StartNew();
        if (!await _places.WaitAsync(limit, cancellation).ConfigureAwait(false))
        {
            throw new TimeoutException();
        }

        var left = limit - watch.Elapsed;
        var answer = AskAsync(new JsonObject { ["call"] = call, ["limit_ms"] = (long)Math.Max(0, left.TotalMilliseconds) });
        try
        {
            return await answer.WaitAsync(left + Grace, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _ = answer.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    // Without a token: a message that is cut in the middle would break the channel. The place is free when the answer is there.
    private async Task<JsonNode?> AskAsync(JsonObject args)
    {
        try
        {
            return await connection.CallAsync(method, args).ConfigureAwait(false);
        }
        finally
        {
            _places.Release();
        }
    }
}
