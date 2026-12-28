using System.Collections.Concurrent;
using Aiflow.Plugin;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>How a call of a tool or of a check ended.</summary>
internal enum CallEnd
{
    /// <summary>Exit code 0, or the method says so.</summary>
    Passed,

    /// <summary>Another exit code, or the method says so.</summary>
    Refused,

    /// <summary>It did not work: the time is over, the program did not start, an exception.</summary>
    Broken,
}

/// <param name="Text">The answer, or why there is none.</param>
internal sealed record CallAnswer(CallEnd End, string Text);

/// <summary>An entry of the manifest that can be called.</summary>
/// <param name="Command">The script on this system; null: a method.</param>
/// <param name="TimedOut">The text when the time limit is over.</param>
internal sealed record CallTarget(string Name, IReadOnlyList<string>? Command, string TimedOut);

/// <summary>
/// The declared tools or checks of a plugin in its process: the methods that it registers and the scripts. A call always ends
/// by its time limit, also when the method goes on.
/// </summary>
/// <param name="what">An entry by its name in a text: <c>the tool find_idea</c>.</param>
/// <param name="unknown">The refusal of a name that the manifest does not have.</param>
/// <param name="parallel">So many calls run at the same time.</param>
/// <param name="script">What a script gets for a call.</param>
/// <param name="package">The folder of the package.</param>
/// <param name="data">The data folder of the plugin.</param>
/// <param name="stopping">Cancelled when the plugin has to stop: ends the calls.</param>
internal sealed class PluginCalls<TCall>(IReadOnlyList<CallTarget> declared, Func<string, string> what, Func<string, string> unknown, int parallel,
    Func<TCall, ScriptCall> script, string package, string data, IPluginLog log, CancellationToken stopping)
{
    private readonly ConcurrentDictionary<string, Func<TCall, CancellationToken, Task<CallAnswer>>> _methods = new(StringComparer.Ordinal);
    private readonly ToolScripts _scripts = new(package, data);
    private readonly SemaphoreSlim _places = new(parallel);
    private volatile bool _started;

    /// <summary>Sets the method of an entry.</summary>
    /// <exception cref="PluginException">There is no such entry, it needs no method, or it is too late.</exception>
    public void Register(string name, Func<TCall, CancellationToken, Task<CallAnswer>> method)
    {
        if (_started)
        {
            throw new PluginException(L($"{what(name)}: метод регистрируют в StartAsync, а плагин уже запущен",
                $"{what(name)}: a method is registered in StartAsync, and the plugin has started already"));
        }

        var target = Find(name) ?? throw new PluginException(unknown(name));
        if (target.Command is not null)
        {
            throw new PluginException(L($"{what(name)} — скрипт, метод не нужен", $"{what(name)} is a script and takes no method"));
        }

        if (!_methods.TryAdd(name, method))
        {
            throw new PluginException(L($"{what(name)}: метод уже есть", $"{what(name)} has a method already"));
        }
    }

    /// <summary>The plugin has started: no more methods.</summary>
    /// <exception cref="PluginLoadException">An entry has neither a script nor a method.</exception>
    public void Started()
    {
        _started = true;
        if (declared.FirstOrDefault(t => t.Command is null && !_methods.ContainsKey(t.Name)) is { } empty)
        {
            throw new PluginLoadException(L($"{what(empty.Name)}: нет ни скрипта, ни метода в коде плагина",
                $"{what(empty.Name)} has no script and no method in the code of the plugin"));
        }
    }

    /// <summary>Calls an entry; every failure is an answer.</summary>
    /// <param name="limit">What is left of the time limit.</param>
    public async Task<CallAnswer> CallAsync(string name, TCall call, TimeSpan limit)
    {
        if (Find(name) is not { } target)
        {
            return new CallAnswer(CallEnd.Broken, unknown(name));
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
            return Ended(target);
        }

        // the place and the token are free only when the work ends, which a method can put off
        var work = Task.Run(async () =>
        {
            try
            {
                return await WorkAsync(target, call, token).ConfigureAwait(false);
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
            return await (target.Command is null ? work.WaitAsync(token) : work).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Ended(target);
        }
    }

    /// <summary>Kills the scripts that still run.</summary>
    public void Kill() => _scripts.Kill();

    private CallTarget? Find(string name) => declared.FirstOrDefault(t => t.Name == name);

    private CallAnswer Ended(CallTarget target) => new(CallEnd.Broken, stopping.IsCancellationRequested
        ? L("плагин останавливается", "the plugin is stopping")
        : target.TimedOut);

    private async Task<CallAnswer> WorkAsync(CallTarget target, TCall call, CancellationToken time)
    {
        try
        {
            return target.Command is { } command
                ? await _scripts.RunAsync(command, script(call), time).ConfigureAwait(false)
                : await _methods[target.Name](call, time).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // whatever the plugin throws is the answer of this call; the plugin goes on
        catch (Exception e) when (e is not OperationCanceledException || !time.IsCancellationRequested)
#pragma warning restore CA1031
        {
            log.Error(L($"{what(target.Name)}: вызов не выполнен", $"the call of {what(target.Name)} failed"), e);
            return new CallAnswer(CallEnd.Broken, PluginLoadException.TextOf(e));
        }
    }
}
