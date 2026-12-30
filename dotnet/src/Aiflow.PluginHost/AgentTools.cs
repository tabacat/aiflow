using Aiflow.Plugin;
using Aiflow.Plugin.Agents.Tools;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>
/// The declared tools of a plugin in its process: the methods that it registers through <see cref="IAgentTools"/> and the
/// scripts. A call always ends by its time limit, also when the method goes on.
/// </summary>
/// <param name="declared">The tools of <c>plugin.json</c>.</param>
/// <param name="package">The folder of the package.</param>
/// <param name="data">The data folder of the plugin.</param>
/// <param name="stopping">Cancelled when the plugin has to stop: ends the calls.</param>
public sealed class AgentTools(IReadOnlyList<PluginTool> declared, string package, string data, IPluginLog log, CancellationToken stopping) : IAgentTools
{
    /// <summary>A longer answer is cut, in characters.</summary>
    public const int MaxAnswer = 100_000;

    private readonly PluginCalls<ToolCall> _calls = new([.. declared.Select(t => new CallTarget(t.Name, t.Command, t.TimedOut))],
        name => L($"инструмент {name}", $"the tool {name}"), NoTool, PluginTool.Parallel, ScriptOf, package, data, log, stopping);

    public void OnCall(string name, Func<ToolCall, CancellationToken, Task<ToolResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _calls.Register(name, async (call, time) => await handler(call, time).ConfigureAwait(false) is { } result
            ? new CallAnswer(result.IsError ? CallEnd.Refused : CallEnd.Passed, result.Text)
            : new CallAnswer(CallEnd.Broken, L($"инструмент {name} ничего не вернул", $"the tool {name} returned nothing")));
    }

    /// <summary>The refusal of a name that <c>plugin.json</c> does not have.</summary>
    public static string NoTool(string name) =>
        L($"в {PluginManifest.FileName} нет инструмента {name}", $"{PluginManifest.FileName} has no tool {name}");

    /// <summary>The plugin has started: no more methods.</summary>
    /// <exception cref="PluginLoadException">A tool has neither a script nor a method.</exception>
    public void Started() => _calls.Started();

    /// <summary>Calls a tool; every failure is an error in the answer.</summary>
    /// <param name="limit">What is left of the time limit of the tool.</param>
    public async Task<ToolResult> CallAsync(ToolCall call, TimeSpan limit)
    {
        var answer = await _calls.CallAsync(call.Tool, call, limit).ConfigureAwait(false);
        return Cut(answer.End == CallEnd.Passed ? ToolResult.Ok(answer.Text) : ToolResult.Fail(answer.Text));
    }

    /// <summary>Kills the scripts that still run.</summary>
    internal void Kill() => _calls.Kill();

    private static ScriptCall ScriptOf(ToolCall call) => new(call.Input, [("TAKT_TOOL", call.Tool), ("AIFLOW_TOOL", call.Tool), .. ScriptCall.Context(call.Context.Project,
        call.Context.ProjectFolder, call.Context.Task, call.Context.WorkFolder, call.Context.Plugin, call.Context.Agent)]);

    private static ToolResult Cut(ToolResult result)
    {
        if (result.Text.Length <= MaxAnswer)
        {
            return result;
        }

        var end = char.IsHighSurrogate(result.Text[MaxAnswer - 1]) ? MaxAnswer - 1 : MaxAnswer;
        return result with { Text = result.Text[..end] + "\n" + L($"[takt: ответ обрезан до {MaxAnswer} знаков]", $"[takt: the answer is cut to {MaxAnswer} characters]") };
    }
}
