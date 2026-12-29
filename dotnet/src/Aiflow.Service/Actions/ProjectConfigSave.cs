using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Service.CliTools;
using Aiflow.Service.Desktop;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Actions;

/// <summary>The effective config before a change and the values a reset key takes.</summary>
internal sealed record ConfigLayers(JsonObject Current, JsonObject Fallback);

/// <summary>What the check of a role row asks; a change without such a row needs none of it.</summary>
internal sealed record ConfigTools(Func<CliDetector> Detector, Func<OpencodeModels> Models);

/// <summary>Checked changes of <c>.aiflow/config.json</c>: the new values and the keys that go back to the default.</summary>
internal sealed record ConfigChange(Dictionary<string, JsonNode?> Set, List<string> Reset)
{
    public bool Empty => Set.Count + Reset.Count == 0;

    public string Keys => string.Join(", ", Set.Keys.Concat(Reset.Select(k => k + " ↺")));
}

/// <summary>
/// The one way in which the panel and the plugins change the settings of a project: the check of the values, one write, the line
/// of the journal and a queue pass.
/// </summary>
internal static class ProjectConfigSave
{
    /// <summary>
    /// Writes checked changes. <paramref name="narrow"/> gets the content of the file under its lock and gives what is still to
    /// change; it can refuse with an <see cref="AiflowError"/>. <paramref name="journal"/> writes the line, with the settings
    /// before and after. Nothing to change: no write and no line.
    /// </summary>
    public static void Write(Store store, ConfigChange change, Action<ConfigChange, JsonObject, JsonObject> journal, Action hurry,
        Func<JsonObject, ConfigChange>? narrow = null)
    {
        JsonObject before = [], after = [];
        var done = change;
        if (!change.Empty)
        {
            store.EditConfig(user =>
            {
                done = narrow?.Invoke(user) ?? change;
                before = store.ConfigWith(user);
                Store.ApplyUpdate(user, done.Set, done.Reset);
                after = store.ConfigWith(user);
                return !done.Empty;
            });
        }

        if (!done.Empty)
        {
            journal(done, before, after);
            hurry(); // the hook reads test_command and the queue its settings at the next pass
        }
    }

    /// <summary>
    /// The checks of a change: every value of <c>set</c> and every key of <c>reset</c>. → what is wrong, <c>{key: text}</c>, or
    /// null and the change with normalized values. <paramref name="local"/>: also the options that only this machine changes.
    /// <paramref name="defaults"/>: the defaults for all projects, where an option only a project has is refused. A role row is checked as a whole: the
    /// model and the effort against the tool the row will have (from <c>set</c>, a reset, or <paramref name="layers"/>),
    /// a new tool against the registry (known, can run the role, connected).
    /// </summary>
    public static JsonObject? Check(JsonObject payload, bool local, bool defaults, ConfigTools tools, ConfigLayers layers, out ConfigChange change)
    {
        var set = payload["set"] as JsonObject ?? [];
        var reset = (payload["reset"] as JsonArray ?? []).Select(JsonRead.AsString).ToList();
        var fields = new JsonObject();
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        List<string> resetKeys = [];
        change = new ConfigChange(values, resetKeys);

        bool Known(string key, out ProjectOption option)
        {
            if (!ProjectOptions.TryGet(key, out option))
            {
                fields[key] = L("неизвестная опция", "unknown option");
                return false;
            }

            if (option.LocalOnly && !local)
            {
                fields[key] = L("меняется только в локальной панели", "changed only in the local panel");
                return false;
            }

            if (defaults && ProjectOptions.IsProjectOnly(key))
            {
                fields[key] = L("только для проекта — задаётся в его настройках", "a project's own option: set it in the project's settings");
                return false;
            }

            return true;
        }

        foreach (var key in reset)
        {
            if (key is not null && Known(key, out _))
            {
                resetKeys.Add(key);
            }
        }

        // the value a key will have after the call
        var resets = resetKeys.ToHashSet(StringComparer.Ordinal);
        JsonNode? After(string key) => set.ContainsKey(key) ? set[key]
            : resets.Contains(key) ? ProjectOptions.Get(layers.Fallback, key) : ProjectOptions.Get(layers.Current, key);
        var globalConfig = GlobalSettings.ReadConfig();
        var globalTools = globalConfig[GlobalSettings.ToolsKey] as JsonObject;
        string ResolveTool(string toolKey, JsonNode? node) =>
            JsonRead.AsString(node)?.Trim() is { Length: > 0 } explicitTool
                ? explicitTool
                : CliRegistry.ResolveDefaultTool(globalConfig, globalTools, forReviewer: toolKey == "reviewer_tool") ?? string.Empty;
        string ToolAfter(string toolKey) => ResolveTool(toolKey, After(toolKey));

        // the model and effort of a row whose tool changes are checked against the new tool, also when unchanged
        var keys = set.Select(kv => kv.Key).ToList();
        var changedTools = ProjectOptions.All.Where(o => o.Kind == OptionKind.Tool && (set.ContainsKey(o.Key) || resets.Contains(o.Key))
            && ToolAfter(o.Key) != ResolveTool(o.Key, ProjectOptions.Get(layers.Current, o.Key))).Select(o => o.Key).ToHashSet();
        keys.AddRange(ProjectOptions.All.Where(o => changedTools.Contains(o.ToolKey) && !set.ContainsKey(o.Key)).Select(o => o.Key));
        keys.AddRange(changedTools.Where(k => !set.ContainsKey(k))); // a reset tool key: the tool it falls back to is checked too

        Registry? registry = null;
        foreach (var key in keys)
        {
            if (set.ContainsKey(key) && !Known(key, out _))
            {
                continue;
            }

            ProjectOptions.TryGet(key, out var option);
            var value = After(key);
            string? error;
            JsonNode? normalized;
            if (option.Kind == OptionKind.Tool)
            {
                error = ProjectOptions.Check(option, value, out normalized);
                if (error is null && changedTools.Contains(key))
                {
                    registry ??= new Registry(tools.Detector(), probe: true);
                    error = registry.ToolError(option, ResolveTool(option.Key, normalized));
                }
            }
            else if (option.ToolKey.Length > 0)
            {
                var tool = ToolAfter(option.ToolKey);
                registry ??= new Registry(tools.Detector(), probe: changedTools.Count > 0);
                error = ProjectOptions.Check(option, value, out normalized, tool, registry.Name(tool));
                if (error is null && option.Kind == OptionKind.Model)
                {
                    var modelVal = JsonRead.Str(normalized);
                    if (CliRegistry.Current.Find(tool) is { } pluginCli)
                    {
                        if (modelVal.Length > 0 && pluginCli.Capabilities.ModelFormat == "provider/model" && !OpencodeModels.ModelRegex().IsMatch(modelVal))
                        {
                            error = L("модель: формат provider/model (например openai/gpt-5)", "model: expected provider/model format (e.g. openai/gpt-5)");
                        }
                        else if (modelVal.Length > 0 && pluginCli.Capabilities.FixedModels.Count > 0 && !pluginCli.Capabilities.FixedModels.Contains(modelVal, StringComparer.Ordinal))
                        {
                            error = L($"модель: одна из {string.Join(", ", pluginCli.Capabilities.FixedModels)}", $"model: one of {string.Join(", ", pluginCli.Capabilities.FixedModels)}");
                        }
                    }
                    else if (tool == CliCatalog.Opencode)
                    {
                        error = ReviewerModelError(tools.Models(), modelVal);
                    }
                }

                // the levels of the catalogue hold only when the installed CLI takes them (an opencode without --variant)
                if (error is null && option.Kind == OptionKind.Effort && JsonRead.Str(normalized).Length > 0 && !registry.TakesEffort(tool))
                {
                    var name = registry.Name(tool) ?? tool;
                    error = L($"effort у {name} не настраивается: установленная версия его не принимает",
                        $"{name} has no effort setting: the installed version does not take it");
                }
            }
            else
            {
                error = ProjectOptions.Check(option, value, out normalized);
            }

            if (error is not null)
            {
                fields[key] = error;
            }
            else if (set.ContainsKey(key))
            {
                values[key] = normalized;
            }
        }

        return fields.Count == 0 ? null : fields;
    }

    /// <summary>
    /// The CLIs of the registry for the checks of a role row: the last detection, probed again only when
    /// <paramref name="probe"/> (a tool of a row changes and must be connected).
    /// </summary>
    private sealed class Registry(CliDetector detector, bool probe)
    {
        private List<JsonObject> _rows = Rows(detector, probe);
        private readonly IReadOnlyList<CustomCli> _customs = CliToolConfig.Customs(GlobalSettings.ReadTools());

        private static List<JsonObject> Rows(CliDetector detector, bool probe) =>
            [.. ((probe ? detector.Tools()["tools"] : detector.Cached()) as JsonArray ?? []).OfType<JsonObject>()];

        /// <summary>
        /// Whether the installed CLI takes the effort levels of its catalogue entry: its row has <c>efforts</c>. A CLI not
        /// detected yet is probed first.
        /// </summary>
        public bool TakesEffort(string id)
        {
            if (CliRegistry.Current.Find(id) is { } plugin)
            {
                return plugin.Capabilities.Efforts.Count > 0;
            }

            // only the installed opencode can lack the levels of its catalogue entry: the others need no detection
            if (id != CliCatalog.Opencode)
            {
                return CliCatalog.Find(id)?.Efforts is not null;
            }

            if (_rows.All(r => JsonRead.AsString(r["id"]) != id))
            {
                _rows = Rows(detector, probe: true);
            }

            return _rows.FirstOrDefault(r => JsonRead.AsString(r["id"]) == id)?["efforts"] is JsonArray;
        }

        /// <summary>The name of a CLI for a refusal; null for an unknown id.</summary>
        public string? Name(string id) =>
            CliRegistry.Current.Find(id)?.Name ?? CliCatalog.Find(id)?.Name ?? _customs.FirstOrDefault(c => c.Id == id)?.Name;

        /// <summary>A new tool of a row: known, can run the role, connected.</summary>
        public string? ToolError(ProjectOption option, string id)
        {
            var plugin = CliRegistry.Current.Find(id);
            var spec = plugin is null ? CliCatalog.Find(id) : null;
            var custom = plugin is null && spec is null ? _customs.FirstOrDefault(c => c.Id == id) : null;
            if (plugin is null && spec is null && custom is null)
            {
                return L($"нет такого CLI: {id}", $"there is no such CLI: {id}");
            }

            var name = Name(id)!;
            if (option.Session && custom is not null && !custom.Session)
            {
                return L($"у CLI «{name}» нет команды продолжения — добавьте её в «Инструменты»",
                    $"the CLI “{name}” has no continuation command — add it in “Tools”");
            }

            if (option.Session && custom is null && (plugin is not null ? !plugin.Capabilities.Session : spec?.Session != true))
            {
                return L($"{name}: появится с запуском сессий на других CLI", $"{name}: comes with sessions on other CLIs");
            }

            if (option.Key == "reviewer_tool" && (plugin is not null ? !plugin.Capabilities.Reviews : spec is { Reviews: false }))
            {
                return L($"{name} не может быть ревьюером: выберите другой инструмент", $"{name} cannot be the reviewer: choose another tool");
            }

            var row = _rows.FirstOrDefault(r => JsonRead.AsString(r["id"]) == id);
            var state = JsonRead.AsString(row?["state"]) ?? CliStates.Missing;
            if (state != CliStates.Ok)
            {
                var why = CliDetector.Why(state);
                return L($"{name} не подключён ({why}): подключите его в настройках aiflow, раздел «Инструменты»",
                    $"{name} is not connected ({why}): connect it in the aiflow settings, section “Tools”");
            }

            return null;
        }
    }

    /// <summary>The checks of <c>set_reviewer_model</c>: provider/model, and a name close to one of the opencode list is a typo.</summary>
    public static string? ReviewerModelError(OpencodeModels models, string value)
    {
        if (value.Length == 0)
        {
            return null;
        }

        if (!OpencodeModels.ModelRegex().IsMatch(value))
        {
            return L("модель указывается как provider/model, например deepseek/deepseek-chat",
                "give the model as provider/model, e.g. deepseek/deepseek-chat");
        }

        var note = Models.UnknownModelNote(value, models.Get().Items);
        return note.Length > 0 ? note : null;
    }
}
