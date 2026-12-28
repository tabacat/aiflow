using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using Aiflow.Server.Modes;
using Aiflow.Service.Plugins;
using static Aiflow.Core.Lang;
using static Aiflow.Service.Actions.ActionReplies;

namespace Aiflow.Service.Actions;

/// <summary>
/// The app plugins in the settings of the local panel. Each action that changes something answers with the new list, as
/// <c>get_app_plugins</c>. The panel of <c>aiflow ui</c> has no service and so no plugins.
/// </summary>
internal sealed class AppPluginActions(PanelContext context)
{
    /// <summary>How long the list waits for the first reading of the sources; the answer of a change does not wait.</summary>
    private static readonly TimeSpan FirstRead = TimeSpan.FromSeconds(15);

    internal void AddTo(Dictionary<string, ActionHandler> handlers)
    {
        handlers["get_app_plugins"] = (_, _, _) => Run(p => p.List(FirstRead));
        handlers["refresh_app_plugins"] = (_, _, _) => Listed(p => p.RefreshNow());
        handlers["add_app_plugin_source"] = (_, b, _) => Listed(p => p.AddSource(Value(b)));
        handlers["remove_app_plugin_source"] = (_, b, _) => Listed(p => p.RemoveSource(Value(b)));
        handlers["prepare_app_plugin"] = (_, b, _) => Run(p => new JsonObject { ["package"] = p.Prepare(IdOf(b), Text(b, "source")) });
        handlers["install_app_plugin"] = (_, b, _) => Listed(p => p.Install(Text(b, "token"),
            [.. (b["critical"] as JsonArray ?? []).Select(r => JsonRead.Str(r))]));
        handlers["enable_app_plugin"] = (_, b, _) => Listed(p => p.Enable(IdOf(b), Flag(b, "enabled")));
        handlers["restart_app_plugin"] = (_, b, _) => Listed(p => p.Restart(IdOf(b)));
        handlers["remove_app_plugin"] = (_, b, _) => Listed(p => p.Remove(IdOf(b), JsonRead.Truthy(b["data"])));
        handlers["set_app_plugin_task_limit"] = (_, b, _) => Listed(p => p.SetTaskLimit(IdOf(b), Number(b, "value")));
        handlers["set_app_plugin_agent"] = (_, b, _) => Listed(p => p.SetAgentCli(IdOf(b), Text(b, "agent"), Choice(b)));
        handlers["get_app_plugin_log"] = (_, b, _) => Run(p => new JsonObject { ["log"] = p.Log(IdOf(b)) });
    }

    private static string IdOf(JsonObject body) => Text(body, "id");

    private static string Text(JsonObject body, string field) =>
        JsonRead.AsString(body[field]) is { Length: > 0 } text ? text : throw new AiflowError(L($"нет поля {field}", $"no field {field}"));

    // a missing flag must not turn a plugin off
    private static bool Flag(JsonObject body, string field) =>
        body[field] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : throw new AiflowError(L($"нет поля {field}", $"no field {field}"));

    private static double Number(JsonObject body, string field) =>
        body[field] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number ? JsonRead.Float(value)!.Value
            : throw new AiflowError(L($"поле {field} — не число", $"the field {field} is not a number"));

    // null gives the decision back to the plugin; a missing value must not do that
    private static PluginAgentCli? Choice(JsonObject body) => !body.TryGetPropertyValue("value", out var value)
        ? throw new AiflowError(L("нет поля value", "no field value"))
        : value switch
        {
            null => null,
            JsonObject choice => PluginAgentCli.Of(choice),
            _ => throw new AiflowError(L("поле value — не объект", "the field value is not an object")),
        };

    private (int, JsonObject) Listed(Action<AppPlugins> act) => Run(p =>
    {
        act(p);
        return p.List(TimeSpan.Zero);
    });

    private (int, JsonObject) Run(Func<AppPlugins, JsonObject> act)
    {
        if (context.Host is not { } host)
        {
            return Error(400, L("плагины работают только в службе aiflow", "plugins work only in the aiflow service"));
        }

        try
        {
            return (200, act(host.Plugins));
        }
        catch (Exception e) when (e is AiflowError or IOException or UnauthorizedAccessException)
        {
            return Error(400, e.Message);
        }
    }
}
