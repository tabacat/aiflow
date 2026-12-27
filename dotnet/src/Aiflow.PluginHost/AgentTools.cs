using System.Collections.Concurrent;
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

    private readonly ConcurrentDictionary<string, Func<ToolCall, CancellationToken, Task<ToolResult>>> _methods = new(StringComparer.Ordinal);
    private readonly ToolScripts _scripts = new(package, data);
    private readonly SemaphoreSlim _places = new(PluginTool.Parallel);
    private volatile bool _started;

    public void OnCall(string name, Func<ToolCall, CancellationToken, Task<ToolResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (_started)
        {
            throw new PluginException(L($"инструмент {name}: метод регистрируют в StartAsync, а плагин уже запущен",
                $"the tool {name}: a method is registered in StartAsync, and the plugin has started already"));
        }

        var tool = Find(name) ?? throw new PluginException(NoTool(name));
        if (tool.Command is not null)
        {
            throw new PluginException(L($"инструмент {name} — скрипт, метод ему не нужен", $"the tool {name} is a script and takes no method"));
        }

        if (!_methods.TryAdd(name, handler))
        {
            throw new PluginException(L($"у инструмента {name} уже есть метод", $"the tool {name} has a method already"));
        }
    }

    /// <summary>The refusal of a name that <c>plugin.json</c> does not have.</summary>
    public static string NoTool(string name) =>
        L($"в {PluginManifest.FileName} нет инструмента {name}", $"{PluginManifest.FileName} has no tool {name}");

    /// <summary>The plugin has started: no more methods.</summary>
    /// <exception cref="PluginLoadException">A tool has neither a script nor a method.</exception>
    public void Started()
    {
        _started = true;
        if (declared.FirstOrDefault(t => t.Command is null && !_methods.ContainsKey(t.Name)) is { } empty)
        {
            throw new PluginLoadException(L($"у инструмента {empty.Name} нет ни скрипта, ни метода в коде плагина",
                $"the tool {empty.Name} has no script and no method in the code of the plugin"));
        }
    }

    /// <summary>Calls a tool; every failure is an error in the answer.</summary>
    /// <param name="limit">What is left of the time limit of the tool.</param>
    public async Task<ToolResult> CallAsync(ToolCall call, TimeSpan limit)
    {
        if (Find(call.Tool) is not { } tool)
        {
            return ToolResult.Fail(NoTool(call.Tool));
        }

        var time = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var token = time.Token; // the source is disposed when the work ends
        time.CancelAfter(limit > TimeSpan.Zero ? limit : TimeSpan.Zero);
        try
        {
            await _places.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            time.Dispose();
            return Ended(tool);
        }

        // the place and the token are free only when the work ends, which a method can put off
        var work = Task.Run(async () =>
        {
            try
            {
                return await WorkAsync(tool, call, token).ConfigureAwait(false);
            }
            finally
            {
                _places.Release();
                time.Dispose();
            }
        }, CancellationToken.None);
        try
        {
            // a script is waited for: when its time is over, it is killed and then the answer comes
            return Cut(await (tool.Command is null ? work.WaitAsync(token) : work).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            return Ended(tool);
        }
    }

    /// <summary>Kills the scripts that still run.</summary>
    internal void Kill() => _scripts.Kill();

    private static ToolResult Cut(ToolResult result)
    {
        if (result.Text.Length <= MaxAnswer)
        {
            return result;
        }

        var end = char.IsHighSurrogate(result.Text[MaxAnswer - 1]) ? MaxAnswer - 1 : MaxAnswer;
        return result with { Text = result.Text[..end] + "\n" + L($"[aiflow: ответ обрезан до {MaxAnswer} знаков]", $"[aiflow: the answer is cut to {MaxAnswer} characters]") };
    }

    private PluginTool? Find(string name) => declared.FirstOrDefault(t => t.Name == name);

    private ToolResult Ended(PluginTool tool) => ToolResult.Fail(stopping.IsCancellationRequested
        ? L("плагин останавливается", "the plugin is stopping")
        : tool.TimedOut);

    private async Task<ToolResult> WorkAsync(PluginTool tool, ToolCall call, CancellationToken time)
    {
        try
        {
            return tool.Command is { } command
                ? await _scripts.RunAsync(command, call, time).ConfigureAwait(false)
                : await _methods[tool.Name](call, time).ConfigureAwait(false)
                    ?? ToolResult.Fail(L($"инструмент {tool.Name} ничего не вернул", $"the tool {tool.Name} returned nothing"));
        }
#pragma warning disable CA1031 // whatever the plugin throws is the answer of this call; the plugin goes on
        catch (Exception e) when (e is not OperationCanceledException || !time.IsCancellationRequested)
#pragma warning restore CA1031
        {
            log.Error(L($"вызов инструмента {tool.Name} не выполнен", $"the call of the tool {tool.Name} failed"), e);
            return ToolResult.Fail(PluginLoadException.TextOf(e));
        }
    }
}
