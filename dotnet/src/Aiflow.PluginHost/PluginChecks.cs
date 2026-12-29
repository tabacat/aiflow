using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>
/// The declared checks of a plugin in its process: the methods that it registers through <see cref="IAgents.OnCheck"/> and the
/// scripts.
/// </summary>
/// <param name="declared">The checks of <c>plugin.json</c>.</param>
/// <param name="package">The folder of the package.</param>
/// <param name="data">The data folder of the plugin.</param>
/// <param name="stopping">Cancelled when the plugin has to stop: ends the checks.</param>
public sealed class PluginChecks(IReadOnlyList<PluginAgentCheck> declared, string package, string data, IPluginLog log, CancellationToken stopping)
{
    /// <summary>A longer reason is cut, in characters.</summary>
    public const int MaxReason = 4000;

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly PluginCalls<CheckCall> _calls = new([.. declared.Select(c => new CallTarget(c.Name, c.Command, c.TimedOut))],
        name => L($"проверка {name}", $"the check {name}"), NoCheck, PluginAgentCheck.Parallel, ScriptOf, package, data, log, stopping);

    /// <summary>The refusal of a name that <c>plugin.json</c> does not have.</summary>
    public static string NoCheck(string name) =>
        L($"в {PluginManifest.FileName} нет проверки {name}", $"{PluginManifest.FileName} has no check {name}");

    /// <summary><see cref="IAgents.OnCheck"/>.</summary>
    public void OnCheck(string name, Func<CheckCall, CancellationToken, Task<CheckResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _calls.Register(name, async (call, time) => await handler(call, time).ConfigureAwait(false) is { } result
            ? new CallAnswer(result.Passed ? CallEnd.Passed : CallEnd.Refused, result.Reason ?? string.Empty)
            : new CallAnswer(CallEnd.Broken, L($"проверка {name} ничего не вернула", $"the check {name} returned nothing")));
    }

    /// <summary>The plugin has started: no more methods.</summary>
    /// <exception cref="PluginLoadException">A check has neither a script nor a method.</exception>
    public void Started() => _calls.Started();

    /// <summary>Runs a check.</summary>
    /// <param name="limit">What is left of the time limit of the check.</param>
    /// <exception cref="PluginCallException">The plugin had to stop during the check: nobody knows its outcome.</exception>
    public async Task<AgentCheckOutcome> CallAsync(CheckCall call, TimeSpan limit)
    {
        var answer = await _calls.CallAsync(call.Check, call, limit).ConfigureAwait(false);
        if (answer.End == CallEnd.Passed)
        {
            return new AgentCheckOutcome(AgentCheckOutcome.Passed);
        }

        if (stopping.IsCancellationRequested)
        {
            // also a refusal: a killed script or a cancelled method says no without a look at the result
            throw new PluginCallException(PluginCallException.Closed, L("плагин останавливается", "the plugin is stopping"));
        }

        var reason = answer.Text.Trim();
        return new AgentCheckOutcome(answer.End == CallEnd.Refused ? AgentCheckOutcome.Refused : AgentCheckOutcome.Broken,
            reason.Length > 0 ? Cut(reason) : L($"проверка {call.Check} не назвала причину", $"the check {call.Check} gave no reason"));
    }

    /// <summary>Kills the scripts that still run.</summary>
    internal void Kill() => _calls.Kill();

    private static string Cut(string reason) =>
        reason.Length <= MaxReason ? reason : reason[..(char.IsHighSurrogate(reason[MaxReason - 1]) ? MaxReason - 1 : MaxReason)];

    private static ScriptCall ScriptOf(CheckCall call)
    {
        var input = new JsonObject
        {
            ["check"] = call.Check,
            ["phase"] = call.Phase,
            ["input"] = call.Input,
            ["format"] = call.Format,
            ["result"] = call.Result,
        };
        var context = call.Context;
        return new ScriptCall(input.ToJsonString(Readable), [
            ("TAKT_CHECK", call.Check), ("TAKT_PHASE", call.Phase), ("TAKT_RESULT_FILE", call.Result),
            ("AIFLOW_CHECK", call.Check), ("AIFLOW_PHASE", call.Phase), ("AIFLOW_RESULT_FILE", call.Result),
            .. ScriptCall.Context(context.Project, context.ProjectFolder, context.Task, context.WorkFolder, context.Plugin, context.Agent)]);
    }
}
