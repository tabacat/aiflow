using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Server.Modes;
using static Aiflow.Core.Lang;
using static Aiflow.Service.Actions.ActionReplies;

namespace Aiflow.Service.Actions;

/// <summary>
/// The actions of the «Tools» card and of the first-run wizard: the agent CLIs of the machine (<see cref="CliCatalog"/>,
/// <c>tools</c> and <c>tools_setup</c> of the service file). Only the local panel: the registry marks them local.
/// Every answer that changes something carries the whole list again, as <c>get_tools</c>.
/// </summary>
public sealed partial class PanelActions
{
    /// <summary>The handlers of the tool actions, added to <see cref="Handlers"/>.</summary>
    private void AddToolHandlers(Dictionary<string, ActionHandler> handlers)
    {
        handlers["get_tools"] = (_, b, _) => (200, Used(_c.ToolsDetector.Tools(refresh: JsonRead.Truthy(b["refresh"]))));
        handlers["check_tool"] = (_, b, _) => CheckTool(b);
        handlers["set_tool"] = (_, b, _) => SetTool(b);
        handlers["add_tool"] = (_, b, _) => AddTool(b);
        handlers["remove_tool"] = (_, b, _) => RemoveTool(b);
        handlers["refresh_tool_models"] = (_, b, _) => RefreshToolModels(b);
        handlers["tool_login"] = (_, b, _) => ToolLogin(b);
        handlers["finish_tools_setup"] = (_, b, _) => FinishToolsSetup(b);
    }

    private static string ToolId(JsonObject body) => JsonRead.AsString(body["id"])?.Trim() ?? string.Empty;

    // a known CLI (enabled plugin, built-in catalogue, or one the user added)
    private static bool KnownTool(string id) =>
        CliRegistry.Current.Find(id) is not null
        || CliCatalog.Find(id) is not null
        || CliToolConfig.Customs(GlobalSettings.ReadTools()).Any(c => c.Id == id);

    private static (int, JsonObject) NoSuchTool() => Error(400, L("такого CLI нет", "there is no such CLI"));

    /// <summary>
    /// The roles that chose a CLI: the effective <c>*_tool</c> keys of every project of the service (by the folder name)
    /// and of the defaults for all projects (project null).
    /// </summary>
    private List<ToolUse> ToolUses()
    {
        var configs = new List<(string?, System.Text.Json.Nodes.JsonObject)>();
        foreach (var (_, store) in _c.Projects.Stores())
        {
            configs.Add((Path.GetFileName(store.Root.TrimEnd('/', '\\')), store.Config()));
        }

        configs.Add((null, Store.Defaults(AiflowPaths.Home())));
        return ToolUsage.Scan(configs);
    }

    /// <summary>
    /// The answer of <c>get_tools</c> with <c>used_by</c> of every row filled from <see cref="ToolUses"/>, synthetic
    /// <c>upgrade_prompt</c> rows for configured-but-uninstalled CLI IDs, and <c>installable_plugins</c>.
    /// </summary>
    private JsonObject Used(JsonObject output)
    {
        var uses = ToolUses();
        var toolsArr = output["tools"] as JsonArray ?? [];
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in toolsArr.OfType<JsonObject>())
        {
            var id = JsonRead.AsString(row["id"]);
            if (id is not null)
            {
                present.Add(id);
            }

            row["used_by"] = ToolUsage.Json(uses.Where(u => u.Tool == id));
        }

        var offered = OfferedPlugins();
        foreach (var missingId in uses.Select(u => u.Tool).Where(id => id.Length > 0 && !present.Contains(id)).Distinct(StringComparer.Ordinal))
        {
            var abbr = missingId.Length >= 2 ? missingId[..2].ToUpperInvariant() : missingId.ToUpperInvariant();
            var missingRow = new JsonObject
            {
                ["id"] = missingId,
                ["name"] = missingId,
                ["abbr"] = abbr,
                ["custom"] = false,
                ["enabled"] = false,
                ["state"] = CliStates.Missing,
                ["why"] = L("плагин не установлен", "plugin not installed"),
                ["upgrade_prompt"] = true,
                ["plugin_id"] = null,
                ["plugin_installed"] = false,
                ["harnesses"] = new JsonArray(),
                ["models"] = new JsonArray(),
                ["models_fixed"] = false,
                ["model_format"] = null,
                ["model_labels"] = null,
                ["login_raw"] = false,
                ["install_hint"] = null,
                ["session_hint"] = null,
                ["efforts"] = null,
                ["session"] = false,
                ["reviews"] = false,
                ["used_by"] = ToolUsage.Json(uses.Where(u => u.Tool == missingId)),
            };
            if (offered.FirstOrDefault(o =>
                    string.Equals(o.Id, $"cli-{missingId}", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(o.Id, missingId, StringComparison.OrdinalIgnoreCase)) is { } catalogMatch)
            {
                missingRow["catalog_plugin"] = new JsonObject { ["id"] = catalogMatch.Id, ["source"] = catalogMatch.Source };
            }

            toolsArr.Add(missingRow);
        }

        output["installable_plugins"] = new JsonArray([.. offered
            .Where(o => o.Id.StartsWith("cli-", StringComparison.OrdinalIgnoreCase))
            .Select(o => (JsonNode)new JsonObject
            {
                ["id"] = o.Id,
                ["name"] = o.Name,
                ["description"] = o.Description,
                ["version"] = o.Version,
                ["source"] = o.Source,
            })]);
        return output;
    }

    private sealed record OfferedPluginInfo(string Id, string Name, string Description, string Version, string Source);

    private List<OfferedPluginInfo> OfferedPlugins()
    {
        var list = new List<OfferedPluginInfo>();
        if (_c.Host?.Plugins is not { } plugins)
        {
            return list;
        }

        try
        {
            var state = plugins.List(TimeSpan.Zero);
            foreach (var item in (state["offered"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var id = JsonRead.AsString(item["id"]);
                var source = JsonRead.AsString(item["source"]);
                if (id is { Length: > 0 } && source is { Length: > 0 })
                {
                    list.Add(new OfferedPluginInfo(
                        id,
                        JsonRead.AsString(item["name"]) ?? id,
                        JsonRead.AsString(item["description"]) ?? string.Empty,
                        JsonRead.AsString(item["version"]) ?? string.Empty,
                        source));
                }
            }
        }
        catch (Exception)
        {
            // offered catalog list is best-effort
        }

        return list;
    }

    /// <summary><c>check_tool {id}</c>: that CLI is probed again now (with its models).</summary>
    private (int, JsonObject) CheckTool(JsonObject body)
    {
        var id = ToolId(body);
        return KnownTool(id) ? (200, Used(_c.ToolsDetector.Tools(only: id))) : NoSuchTool();
    }

    /// <summary>
    /// <c>set_tool {id, enabled}</c>: aiflow runs the CLI or not. A CLI that a role of a project or of the defaults
    /// chose cannot be disabled: the refusal names the projects and the roles.
    /// </summary>
    private (int, JsonObject) SetTool(JsonObject body)
    {
        var id = ToolId(body);
        if (!KnownTool(id))
        {
            return NoSuchTool();
        }

        if (body["enabled"] is not JsonValue v || v.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
        {
            return Error(400, L("enabled: нужно true или false", "enabled: true or false is needed"));
        }

        var enabled = v.GetValueKind() == System.Text.Json.JsonValueKind.True;
        if (!enabled && ToolUses().Where(u => u.Tool == id).ToList() is { Count: > 0 } uses)
        {
            var name = CliRegistry.Current.Find(id)?.Name
                ?? CliCatalog.Find(id)?.Name
                ?? CliToolConfig.Customs(GlobalSettings.ReadTools()).First(c => c.Id == id).Name;
            return Error(409, ToolUsage.Refusal(name, uses));
        }

        var error = GlobalSettings.EditTools(tools =>
        {
            if (tools[id] is JsonObject entry)
            {
                entry["enabled"] = enabled;
            }
            else
            {
                tools[id] = new JsonObject { ["enabled"] = enabled };
            }

            return null;
        });
        if (error is not null)
        {
            return Error(400, error);
        }

        _c.Host?.Feed.Changed();
        _c.Host?.NodeStateChanged();
        _c.Wake();
        return (200, Used(_c.ToolsDetector.Tools()));
    }

    /// <summary>
    /// <c>add_tool {name, run, models, resume, session_re}</c>: a CLI of the user (with the continuation command and
    /// the session id expression it can run the session roles). Each field is checked (the program of the run command and
    /// of the models command must be found, the models command must answer); on an error nothing is written and
    /// <c>field</c> names the field. → the list.
    /// </summary>
    private (int, JsonObject) AddTool(JsonObject body)
    {
        var name = (JsonRead.AsString(body["name"]) ?? string.Empty).Trim();
        var run = (JsonRead.AsString(body["run"]) ?? string.Empty).Trim();
        var models = (JsonRead.AsString(body["models"]) ?? string.Empty).Trim();
        if (CliToolConfig.CheckName(name) is { } nameError)
        {
            return FieldError("name", nameError);
        }

        var id = CliToolConfig.IdOf(name);
        if (CliToolConfig.Customs(GlobalSettings.ReadTools()).Any(c => c.Id == id)
            || CliRegistry.Current.All.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase) || t.CliId == name.ToLowerInvariant())
            || CliCatalog.All.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase) || t.Id == name.ToLowerInvariant()))
        {
            return FieldError("name", L("такой CLI уже есть", "this CLI is already there"));
        }

        if (CliToolConfig.CheckRun(run) is { } runError)
        {
            return FieldError("run", runError);
        }

        if (_c.ToolsDetector.LocateCustom(run) is null)
        {
            var program = CliToolConfig.Words(run) is { Count: > 0 } w ? w[0] : run;
            return FieldError("run", L($"программа {program} не найдена в PATH", $"the program {program} is not found in PATH"));
        }

        if (CliToolConfig.CheckModels(models) is { } modelsError)
        {
            return FieldError("models", modelsError);
        }

        if (models.Length > 0 && _c.ToolsDetector.CustomModels(models) is { Error: { } listError })
        {
            return FieldError("models", listError);
        }

        var resume = (JsonRead.AsString(body["resume"]) ?? string.Empty).Trim();
        var sessionRe = (JsonRead.AsString(body["session_re"]) ?? string.Empty).Trim();
        if (CliToolConfig.CheckResume(resume, sessionRe) is { } resumeError)
        {
            return FieldError(resumeError.Field, resumeError.Message);
        }

        var cli = new CustomCli(id, name, run, models.Length > 0 ? models : null, true,
            resume.Length > 0 ? resume : null, sessionRe.Length > 0 ? sessionRe : null);
        var error = GlobalSettings.EditTools(tools =>
        {
            if (tools.ContainsKey(id))
            {
                return L("такой CLI уже есть", "this CLI is already there");
            }

            tools[id] = CliToolConfig.Entry(cli);
            return null;
        });
        if (error is not null)
        {
            return FieldError("name", error);
        }

        _c.ToolsDetector.Forget(id);
        var output = Used(_c.ToolsDetector.Tools());
        output["ok"] = true;
        output["id"] = id;
        return (200, output);
    }

    private static (int, JsonObject) FieldError(string field, string message) =>
        (400, new JsonObject { ["error"] = message, ["field"] = field });

    /// <summary><c>remove_tool {id}</c>: only a CLI the user added.</summary>
    private (int, JsonObject) RemoveTool(JsonObject body)
    {
        var id = ToolId(body);
        if (!CliToolConfig.Customs(GlobalSettings.ReadTools()).Any(c => c.Id == id))
        {
            return Error(400, CliRegistry.Current.Find(id) is not null
                ? L("плагин CLI удаляется в разделе «Плагины»", "a CLI plugin is removed in Plugins")
                : CliCatalog.Find(id) is not null
                    ? L("CLI из каталога не удаляется — его можно отключить", "a CLI of the catalogue is not removed: disable it")
                    : L("такого CLI нет", "there is no such CLI"));
        }

        var error = GlobalSettings.EditTools(tools =>
        {
            tools.Remove(id);
            return null;
        });
        if (error is not null)
        {
            return Error(400, error);
        }

        _c.ToolsDetector.Forget(id);
        return (200, Used(_c.ToolsDetector.Tools()));
    }

    /// <summary><c>refresh_tool_models {id}</c>: the models command of that CLI again; its error is <c>models_error</c> of the row.</summary>
    private (int, JsonObject) RefreshToolModels(JsonObject body)
    {
        var id = ToolId(body);
        if (!KnownTool(id))
        {
            return NoSuchTool();
        }

        _c.ToolsDetector.RefreshModels(id);
        return (200, Used(_c.ToolsDetector.Tools()));
    }

    /// <summary>
    /// <c>tool_login {id}</c>: the login command of a CLI of the catalogue in an external terminal (the local panel
    /// only). The card checks the login again when the user comes back.
    /// </summary>
    private (int, JsonObject) ToolLogin(JsonObject body)
    {
        var id = ToolId(body);
        if (CliRegistry.Current.Find(id) is { } plugin)
        {
            var bridge = CliBridge.Current;
            if (bridge is null)
            {
                return Error(400, CliRegistry.MissingPluginError(id));
            }

            JsonObject? res;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                res = bridge.CallAsync(plugin.PluginId, "cli.login", [], cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                return Error(400, e.Message);
            }

            if (res is null)
            {
                return Error(400, CliRegistry.MissingPluginError(id));
            }

            if (JsonRead.AsString(res["error"]) is { Length: > 0 } err)
            {
                return Error(400, err);
            }

            var cmdArr = (res["command"] as JsonArray ?? []).Select(JsonRead.AsString).OfType<string>().ToList();
            if (cmdArr.Count > 0)
            {
                var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var opened = _c.Tabs.OpenCommand(homeDir.Length > 0 ? homeDir : AiflowPaths.Home(), cmdArr, L($"{plugin.Name}: вход", $"{plugin.Name}: sign-in"));
                return Ok(new JsonObject
                {
                    ["where"] = opened,
                    ["command"] = string.Join(' ', cmdArr),
                });
            }

            if (!JsonRead.Truthy(res["ok"]))
            {
                var msg = JsonRead.AsString(res["message"])
                    ?? JsonRead.AsString(res["url"])
                    ?? L($"{plugin.Name}: вход не выполнен", $"{plugin.Name}: sign-in did not complete");
                return Error(400, msg);
            }

            var reply = res.DeepClone().AsObject();
            return Ok(reply);
        }

        var spec = CliCatalog.Find(id);
        if (spec is null)
        {
            return Error(400, L("вход есть только у CLI из каталога", "only a CLI of the catalogue has a login"));
        }

        if (_c.ToolsDetector.LoginCommand(spec) is not { } command)
        {
            return Error(400, L($"{spec.Name} не найден", $"{spec.Name} is not found"));
        }

        var cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var where = _c.Tabs.OpenCommand(cwd.Length > 0 ? cwd : AiflowPaths.Home(), command, L($"{spec.Name}: вход", $"{spec.Name}: sign-in"));
        return Ok(new JsonObject
        {
            ["where"] = where,
            ["command"] = string.Join(' ', command.Skip(1).Prepend(spec.Exes[0])),
        });
    }

    /// <summary>
    /// <c>finish_tools_setup {enable}</c>: the answer of the first-run wizard. «Later» sends no <c>enable</c>: only
    /// <c>tools_setup</c> and <c>default_tools_migrated</c> are set. With <c>enable</c> the found CLIs in it are
    /// enabled and the other found ones disabled, except those a role runs, and <c>default_tool</c>/<c>default_reviewer_tool</c>
    /// are derived from the enabled list.
    /// </summary>
    private (int, JsonObject) FinishToolsSetup(JsonObject body)
    {
        List<string>? enableList = null;
        HashSet<string>? enable = null;
        if (body["enable"] is JsonArray list)
        {
            enableList = [.. list.Select(x => JsonRead.AsString(x) ?? string.Empty)];
            enable = [.. enableList];
            if (enable.FirstOrDefault(id => CliRegistry.Current.Find(id) is null && CliCatalog.Find(id) is null) is { } unknown)
            {
                return Error(400, L($"неизвестный CLI: {unknown}", $"unknown CLI: {unknown}"));
            }
        }
        else if (body["enable"] is not null)
        {
            return Error(400, L("enable: нужен список id", "enable: a list of ids is needed"));
        }

        var found = enable is null
            ? []
            : (_c.ToolsDetector.Tools()["tools"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(t => !JsonRead.Truthy(t["custom"]) && JsonRead.AsString(t["state"]) != CliStates.Missing)
                .Select(t => JsonRead.Str(t["id"])).ToList();
        var used = enable is null ? [] : ToolUses().Select(u => u.Tool).ToHashSet(StringComparer.Ordinal);
        var error = GlobalSettings.EditTools(tools =>
        {
            foreach (var id in found)
            {
                var on = enable!.Contains(id) || used.Contains(id);
                tools[id] = tools[id] is JsonObject entry ? Set(entry, on) : new JsonObject { ["enabled"] = on };
            }

            return null;
        }, setupDone: true, editConfig: cfg =>
        {
            cfg[GlobalSettings.DefaultToolsMigratedKey] = true;
            if (enableList is { Count: > 0 })
            {
                var sessionDefault = enableList.FirstOrDefault(CanSession);
                if (sessionDefault is not null)
                {
                    cfg[GlobalSettings.DefaultTool] = sessionDefault;
                }

                var reviewerDefault = enableList.Contains(CliCatalog.Opencode, StringComparer.Ordinal)
                    ? CliCatalog.Opencode
                    : enableList.FirstOrDefault(CanReview);
                if (reviewerDefault is not null)
                {
                    cfg[GlobalSettings.DefaultReviewerTool] = reviewerDefault;
                }
            }
        });

        static bool CanSession(string id) =>
            CliRegistry.Current.Find(id) is { } p ? p.Capabilities.Session : CliCatalog.Find(id)?.Session == true;

        static bool CanReview(string id) =>
            CliRegistry.Current.Find(id) is { } p ? p.Capabilities.Reviews : CliCatalog.Find(id)?.Reviews == true;
        if (error is not null)
        {
            return Error(400, error);
        }

        _c.Host?.Feed.Changed();
        _c.Host?.NodeStateChanged();
        _c.Wake();
        return (200, Used(_c.ToolsDetector.Tools()));

        static JsonObject Set(JsonObject entry, bool on)
        {
            var copy = entry.DeepClone().AsObject();
            copy["enabled"] = on;
            return copy;
        }
    }
}
