using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Modes;
using Aiflow.Service.Desktop;
using static Aiflow.Core.Lang;
using static Aiflow.Service.Actions.ActionReplies;

namespace Aiflow.Service.Actions;

/// <summary>
/// The project settings window: every option of <c>.aiflow/config.json</c> (<see cref="ProjectOptions"/>), and the same
/// window in the mode of the defaults for all projects (the option keys of <c>~/.aiflow/config.json</c>).
/// </summary>
public sealed partial class PanelActions
{
    /// <summary>
    /// <c>get_project_config</c> <c>{refresh, cached}</c> → <c>{file, mode, sections, options: [{key, value, default, is_set}],
    /// models: {opencode, opencode_error, loading, tools, tools_old}}</c>; <c>default</c> is built-in ← the service file. The aiflow server does
    /// not get the options that only this machine changes (<see cref="ProjectOption.LocalOnly"/>). <c>cached</c>: the answer does not
    /// wait for <c>opencode models</c>; with <c>loading</c> in it the list is old or not there, and the window asks again
    /// without <c>cached</c>. <c>tools</c> comes from the last detection only, never a probe: empty when it is cold, old
    /// (<c>tools_old</c>) only for the local panel with <c>cached</c>, and the window asks <c>get_tools</c> in both cases.
    /// </summary>
    private (int, JsonObject) GetProjectConfig(Store store, JsonObject body, string origin)
    {
        var output = ProjectOptions.Snapshot(store.Config(), store.UserConfig() ?? [], origin == LocalActions.Panel, store.DefaultsConfig(),
            globalConfig: GlobalSettings.ReadConfig());
        output["project_name"] = store.ProjectName();
        output["models"] = ModelList(_c.Models(store), body, origin == LocalActions.Panel);
        return (200, output);
    }

    /// <summary>
    /// <c>set_project_config</c> <c>{set: {key: value}, reset: [key]}</c>: checks every value first and writes the file
    /// once, only the given keys; a reset key is removed from the file. A bad value refuses the whole call with 400 and
    /// <c>fields: {key: text}</c>, nothing written. → the answer of <c>get_project_config</c>.
    /// </summary>
    private (int, JsonObject) SetProjectConfig(Store store, JsonObject body, string origin)
    {
        var local = origin == LocalActions.Panel;
        if (ProjectConfigSave.Check(Payload(body), local, defaults: false, Tools(() => _c.Models(store)),
            new ConfigLayers(store.Config(), store.DefaultsConfig()), out var change) is { } wrong)
        {
            return NotSaved(wrong);
        }

        try
        {
            ProjectConfigSave.Write(store, change, (done, _, _) =>
            {
                var (ru, en) = ActionTexts.Source(origin);
                store.Event("config", null, L($"настройки проекта: {done.Keys} ({ru})", $"project settings: {done.Keys} ({en})"));
            }, () => _c.Hurry(store));
        }
        catch (AiflowError e)
        {
            return Error(400, e.Message);
        }

        if (!change.Empty)
        {
            _c.Host?.Feed.Changed();
            _c.Host?.NodeStateChanged();
        }

        return GetProjectConfig(store, new JsonObject { ["cached"] = true }, origin);
    }

    private ConfigTools Tools(Func<PluginCliModels> models) => new(() => _c.ToolsDetector, models);

    private static (int, JsonObject) NotSaved(JsonObject fields)
    {
        var (status, output) = Error(400, L("не сохранено: проверьте отмеченные опции", "not saved: check the marked options"));
        output["fields"] = fields;
        return (status, output);
    }

    /// <summary>
    /// <c>get_default_config</c> <c>{refresh, cached}</c>: the window in the mode of the defaults for all projects; the shape of
    /// <c>get_project_config</c> with <c>file: "~/.aiflow/config.json"</c>, <c>mode: "defaults"</c> and without the
    /// options only a project has. <c>value</c> = built-in ← service file, <c>default</c> = built-in, <c>is_set</c> = the
    /// service file sets it. A damaged service file is an error: the window shows it instead of the built-in values.
    /// </summary>
    private (int, JsonObject) GetDefaultConfig(JsonObject body)
    {
        var home = AiflowPaths.Home();
        if (DamagedServiceFile(home))
        {
            return Error(400, L("config.json папки Takt повреждён", "config.json of the Takt folder is damaged"));
        }

        var output = ProjectOptions.Snapshot(Store.Defaults(home), Store.ServiceDefaults(home), local: true, Settings.DefaultConfig(),
            defaultsMode: true, globalConfig: GlobalSettings.ReadConfig(home));
        output["models"] = ModelList(_c.Models(home), body, local: true);
        return (200, output);
    }

    /// <summary>
    /// <c>set_default_config</c> <c>{set, reset}</c>: the checks of <c>set_project_config</c>, and an option only a project
    /// has is refused in <c>set</c> and <c>reset</c> (<c>fields</c>); then one locked write of the service file with only
    /// the given keys, every other key of the file stays. Project files do not change: the defaults reach new projects
    /// and the options a later version adds. → the answer of <c>get_default_config</c>.
    /// </summary>
    private (int, JsonObject) SetDefaultConfig(JsonObject body)
    {
        var home = AiflowPaths.Home();
        if (ProjectConfigSave.Check(Payload(body), local: true, defaults: true, Tools(() => _c.Models(home)),
            new ConfigLayers(Store.Defaults(home), Settings.DefaultConfig()), out var change) is { } wrong)
        {
            return NotSaved(wrong);
        }

        if (!change.Empty)
        {
            if (GlobalSettings.UpdateDefaults(change.Set, change.Reset, home) is { } error)
            {
                return Error(400, error);
            }

            _c.Host?.LogLine($"умолчания проектов: {change.Keys}");
            foreach (var (_, store) in _c.Projects.Stores())
            {
                _c.Hurry(store); // a project that lacks a key takes the new default at its next pass
            }
        }

        return GetDefaultConfig(new JsonObject { ["cached"] = true });
    }

    /// <summary>
    /// <c>set_ui_port</c> <c>{value}</c>: the port of the service panel (0: no panel) → <c>{ui_port, url}</c>. The service
    /// moves its panel to the new port at its next loop, without a restart; the page then follows to <c>url</c>.
    /// </summary>
    private (int, JsonObject) SetUiPort(JsonObject body)
    {
        if (GlobalSettings.Set(GlobalSettings.UiPort, body["value"]) is { } error)
        {
            return Error(400, error);
        }

        var port = GlobalSettings.Read().UiPort;
        _c.Wake();
        return Ok(new JsonObject
        {
            [GlobalSettings.UiPort] = port,
            ["url"] = port == 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/"),
        });
    }

    /// <summary><c>set_tick_seconds</c> <c>{value}</c>: seconds between the queue passes of every project (at least 10).</summary>
    private (int, JsonObject) SetTickSeconds(JsonObject body)
    {
        var reply = MachineSettingsActions.SetGlobal(GlobalSettings.TickSeconds, body);
        if (reply.Item1 == 200)
        {
            _c.Wake();
        }

        return reply;
    }

    // the models for the role rows of the window: opencode's (as before) and every CLI's from the last detection
    private JsonObject ModelList(PluginCliModels models, JsonObject body, bool local)
    {
        var fresh = true;
        List<string> items;
        string error;
        var cached = JsonRead.Truthy(Payload(body)["cached"]);
        if (cached)
        {
            (items, error, fresh) = models.Last();
        }
        else
        {
            (items, error) = models.Get(JsonRead.Truthy(Payload(body)["refresh"]));
        }

        // the aiflow server cannot ask for a new detection, and an older page (without `cached`) asks only when there are
        // no rows: neither gets the rows of an old one
        var (tools, old) = _c.ToolsDetector.Last();
        return new JsonObject
        {
            ["opencode"] = new JsonArray([.. items.Select(x => (JsonNode?)x)]),
            ["opencode_error"] = error,
            ["loading"] = !fresh,
            ["tools"] = old && !(cached && local) ? [] : tools,
            ["tools_old"] = old,
        };
    }

    // the service file is there but is not a JSON object
    private static bool DamagedServiceFile(string home)
    {
        var path = GlobalSettings.ConfigPath(home);
        return File.Exists(path) && AiflowJson.Read(path) is not JsonObject;
    }

    /// <summary>
    /// The fields of the window's call. They come in <c>value</c>: the aiflow server passes to the node only
    /// action, project, id, value and later. A call with the fields at the top level is read as well.
    /// </summary>
    private static JsonObject Payload(JsonObject body) => body["value"] as JsonObject ?? body;
}
