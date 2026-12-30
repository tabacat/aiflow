using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Service.Harness;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.CliTools;

/// <summary>
/// What one probe of a CLI found: where it is, its version, the login check (null: not checked), an error, and
/// <paramref name="NoEffort"/>: the installed CLI does not take the effort levels of its catalogue entry (an OpenCode
/// whose <c>opencode run --help</c> does not name <c>--variant</c>).
/// </summary>
public sealed record CliProbe(string? Path, string? Version, bool? SignedIn, string? Error, bool NoEffort = false);

/// <summary>
/// Finds the agent CLIs of the machine for the «Tools» card: a PATH lookup, then the version and the login probes of
/// the catalogue, each at most <see cref="ProbeTimeout"/> seconds, every CLI at the same time. What was found, the models
/// included, stays <see cref="CacheFor"/>, or until that CLI is checked or its models are asked for again. A CLI that is not installed is
/// <see cref="CliStates.Missing"/>, not an error. Programs, the clock and the platform come from the seams.
/// </summary>
public sealed partial class CliDetector(ServiceSeams seams)
{
    /// <summary>The longest wait for one probe, in seconds.</summary>
    public const int ProbeTimeout = 10;

    /// <summary>How long a detection stays.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    private const int MaxModels = 500;

    private readonly object _gate = new();
    private readonly Dictionary<string, (CliProbe Probe, DateTimeOffset At)> _probes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModelList> _models = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (PluginEntry? Entry, DateTimeOffset At)> _plugins = new(StringComparer.Ordinal);

    /// <summary>
    /// <c>get_tools</c>: <c>{tools: [...], setup_done}</c>. <paramref name="refresh"/> probes every CLI again;
    /// <paramref name="only"/> probes that one again (with its models).
    /// </summary>
    public JsonObject Tools(bool refresh = false, string? only = null)
    {
        var config = GlobalSettings.ReadTools();
        var customs = CliToolConfig.Customs(config);
        lock (_gate)
        {
            var now = seams.Clock.GetUtcNow();
            if (only is not null)
            {
                _probes.Remove(only);
                _models.Remove(only);
                _plugins.Remove(only);
            }

            var pluginDescs = CliRegistry.Current.Enabled;

            var stale = new List<Action>();
            foreach (var desc in pluginDescs)
            {
                if (refresh || !_probes.TryGetValue(desc.CliId, out var p) || now - p.At >= CacheFor)
                {
                    _models.Remove(desc.CliId);
                    stale.Add(() => Keep(desc.CliId, ProbePlugin(desc)));
                }
            }

            foreach (var cli in customs)
            {
                if (refresh || !_probes.TryGetValue(cli.Id, out var p) || now - p.At >= CacheFor)
                {
                    _models.Remove(cli.Id);
                    stale.Add(() => Keep(cli.Id, new CliProbe(LocateCustom(cli.Run), null, null, null)));
                }
            }

            // the plugin of every CLI with a plugin harness, as that harness reads it, when the CLI is found
            var harnesses = new Harnesses(Harness());
            foreach (var desc in pluginDescs)
            {
                if (desc.Harnesses.Count > 0 && (refresh || !_plugins.TryGetValue(desc.CliId, out var plugin) || now - plugin.At >= CacheFor))
                {
                    var firstHarness = desc.Harnesses[0].Id;
                    stale.Add(() =>
                    {
                        var entry = harnesses.All.FirstOrDefault(h => h.Name == firstHarness)?.InstalledPlugin();
                        lock (_probes)
                        {
                            _plugins[desc.CliId] = (entry, seams.Clock.GetUtcNow());
                        }
                    });
                }
            }

            RunAll(stale);

            // the models of what was found and has none yet: a second round, after the versions
            var lists = new List<Action>();
            foreach (var desc in pluginDescs.Where(UnlistedPlugin))
            {
                lists.Add(() => ReadPluginModels(desc));
            }

            foreach (var cli in customs.Where(c => c.Models is not null && !_models.ContainsKey(c.Id)))
            {
                if (_probes[cli.Id].Probe.Path is not null)
                {
                    lists.Add(() => StoreModels(cli.Id, CustomModels(cli.Models!)));
                }
            }

            RunAll(lists);
            var items = new JsonArray();
            foreach (var desc in pluginDescs)
            {
                items.Add(Item(desc, config));
            }

            foreach (var cli in customs)
            {
                items.Add(Item(cli));
            }

            return new JsonObject { ["tools"] = items, ["setup_done"] = GlobalSettings.ToolsSetupDone() };
        }
    }

    /// <summary>The row of <see cref="Tools"/> for an enabled CLI plugin id, or null when unknown.</summary>
    public JsonObject? Row(string id, bool models)
    {
        if (CliRegistry.Current.Find(id) is { } desc)
        {
            var config = GlobalSettings.ReadTools();
            lock (_gate)
            {
                if (!_probes.TryGetValue(desc.CliId, out var p) || seams.Clock.GetUtcNow() - p.At >= CacheFor)
                {
                    _models.Remove(desc.CliId);
                    Keep(desc.CliId, ProbePlugin(desc));
                }

                if (models && UnlistedPlugin(desc))
                {
                    ReadPluginModels(desc);
                }

                return Item(desc, config);
            }
        }

        return null;
    }

    /// <summary>
    /// The enabled CLI plugins on which a session can start now: enabled, installed, signed in.
    /// </summary>
    public IReadOnlyList<(string Id, string Name)> ReadyTools()
    {
        var config = GlobalSettings.ReadTools();
        lock (_gate)
        {
            var now = seams.Clock.GetUtcNow();
            var plugins = CliRegistry.Current.Enabled.Where(d => d.Capabilities.Session).ToList();

            var stale = new List<Action>();
            foreach (var d in plugins.Where(d => !_probes.TryGetValue(d.CliId, out var p) || now - p.At >= CacheFor))
            {
                _models.Remove(d.CliId);
                stale.Add(() => Keep(d.CliId, ProbePlugin(d)));
            }

            RunAll(stale);
            var result = new List<(string Id, string Name)>();
            foreach (var d in plugins)
            {
                if (JsonRead.AsString(Item(d, config)["state"]) == CliStates.Ok)
                {
                    result.Add((d.CliId, d.Name));
                }
            }

            return result;
        }
    }

    private bool UnlistedPlugin(CliDescriptor desc) =>
        desc.Capabilities.FixedModels.Count == 0
        && !_models.ContainsKey(desc.CliId)
        && _probes.TryGetValue(desc.CliId, out var p)
        && p.Probe is { Path: not null, Error: null };

    private CliProbe ProbePlugin(CliDescriptor desc)
    {
        var bridge = CliBridge.Current;
        if (bridge is null)
        {
            return new CliProbe(null, null, null, null);
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeTimeout));
            var res = bridge.CallAsync(desc.PluginId, "cli.detect", new JsonObject { ["home"] = AiflowPaths.Home() }, cts.Token).GetAwaiter().GetResult();
            if (res is null)
            {
                return new CliProbe(null, null, null, null);
            }

            var installed = JsonRead.Truthy(res["installed"]);
            if (!installed)
            {
                return new CliProbe(null, null, null, JsonRead.AsString(res["error"]));
            }

            var path = JsonRead.AsString(res["executable"]) ?? desc.CliId;
            var version = JsonRead.AsString(res["version"]);
            var signedIn = JsonRead.Truthy(res["signed_in"]);
            var error = JsonRead.AsString(res["error"]);
            return new CliProbe(path, version, signedIn, error);
        }
        catch (Exception e)
        {
            return new CliProbe(desc.CliId, null, null, e.Message);
        }
    }

    private void ReadPluginModels(CliDescriptor desc)
    {
        var bridge = CliBridge.Current;
        if (bridge is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeTimeout));
            var res = bridge.CallAsync(desc.PluginId, "cli.models", new JsonObject { ["refresh"] = false }, cts.Token).GetAwaiter().GetResult();
            if (res is null)
            {
                return;
            }

            var items = new List<string>();
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var m in (res["models"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (JsonRead.AsString(m["id"]) is { Length: > 0 } mId)
                {
                    items.Add(mId);
                    if (JsonRead.AsString(m["name"]) is { Length: > 0 } mName && mName != mId)
                    {
                        labels[mId] = mName;
                    }
                }
            }

            lock (_probes)
            {
                if (labels.Count > 0)
                {
                    _modelLabels[desc.CliId] = labels;
                }
                else
                {
                    _modelLabels.Remove(desc.CliId);
                }
            }

            var err = JsonRead.AsString(res["error"]);
            StoreModels(desc.CliId, new ModelList(items.Take(MaxModels).ToList(), Time.Iso(seams.Clock), err));
        }
        catch (Exception e)
        {
            StoreModels(desc.CliId, new ModelList([], Time.Iso(seams.Clock), e.Message));
        }
    }

    private readonly Dictionary<string, Dictionary<string, string>> _modelLabels = new(StringComparer.Ordinal);

    /// <summary>
    /// The CLIs as the last detection left them, without a probe: the rows of <see cref="Tools"/> cut to what a role row
    /// of the settings window needs (<c>id, name, state, why, models, models_at, models_error, efforts, session, reviews</c>).
    /// Empty when a CLI was never probed, its detection is older than <see cref="CacheFor"/>, its models were not asked
    /// for or a detection runs right now: the window then asks <c>get_tools</c> itself.
    /// </summary>
    public JsonArray Cached() => Last() is { Old: false } last ? last.Rows : [];

    /// <summary>
    /// <see cref="Cached"/> with the rows of an old detection too (<c>Old</c>). It never waits: the probes of a detection
    /// that runs take many seconds.
    /// </summary>
    public (JsonArray Rows, bool Old) Last()
    {
        var config = GlobalSettings.ReadTools();
        var customs = CliToolConfig.Customs(config);
        if (!Monitor.TryEnter(_gate))
        {
            return ([], true);
        }

        try
        {
            var pluginDescs = CliRegistry.Current.Enabled;
            var ids = pluginDescs.Select(d => d.CliId).Concat(customs.Select(c => c.Id)).ToList();
            if (ids.Any(id => !_probes.ContainsKey(id)) || pluginDescs.Any(UnlistedPlugin))
            {
                return ([], true);
            }

            var now = seams.Clock.GetUtcNow();
            var rows = pluginDescs.Select(d => Item(d, config))
                .Concat(customs.Select(Item));
            string[] keep = ["id", "name", "state", "why", "models", "models_at", "models_error", "efforts", "session", "reviews", "model_format", "models_fixed", "models_source", "model_labels", "session_hint", "plugin_id", "plugin_installed", "harnesses"];
            return (new JsonArray([.. rows.Select(r => (JsonNode?)new JsonObject(keep.Select(k =>
                KeyValuePair.Create(k, r[k]?.DeepClone()))))]), ids.Any(id => now - _probes[id].At >= CacheFor));
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>Why a CLI cannot be chosen for a role, by its state; empty when it can (<see cref="CliStates.Ok"/>).</summary>
    public static string Why(string state) => state switch
    {
        CliStates.Login => L("нужен вход", "sign-in needed"),
        CliStates.Missing => L("не установлен", "not installed"),
        CliStates.Error => L("ошибка запуска", "start error"),
        CliStates.Off => L("отключён", "disabled"),
        _ => string.Empty,
    };

    /// <summary>The models of <paramref name="id"/> again; → the error text, or null.</summary>
    public string? RefreshModels(string id)
    {
        lock (_gate)
        {
            _models.Remove(id);
        }

        var tools = Tools();
        var item = (tools["tools"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(t => JsonRead.AsString(t["id"]) == id);
        return item is null ? L("такого CLI нет", "there is no such CLI") : JsonRead.AsString(item["models_error"]);
    }

    /// <summary>Forgets what was found about <paramref name="id"/> (a removed or a newly added CLI).</summary>
    public void Forget(string id)
    {
        lock (_gate)
        {
            _probes.Remove(id);
            _models.Remove(id);
        }
    }

    /// <summary>The program of a run command of an added CLI (its first word): an existing file, or found on PATH; else null.</summary>
    public string? LocateCustom(string run)
    {
        var words = CliToolConfig.Words(run);
        if (words.Count == 0 || words[0].Length == 0)
        {
            return null;
        }

        return Path.IsPathRooted(words[0]) ? (File.Exists(words[0]) ? words[0] : null) : seams.Which(words[0]);
    }

    /// <summary>The models of a models command of an added CLI; the error says why there are none.</summary>
    public ModelList CustomModels(string command)
    {
        var words = CliToolConfig.Words(command);
        if (words.Count == 0 || LocateCustom(command) is not { } program)
        {
            return new ModelList([], null, L($"программа {(words.Count > 0 ? words[0] : command)} не найдена",
                $"the program {(words.Count > 0 ? words[0] : command)} is not found"));
        }

        return Models([program, .. words.Skip(1)]);
    }

    private HarnessEnv Harness() => seams.HarnessEnv with { Run = seams.Run, Which = seams.Which };

    private void Keep(string id, CliProbe probe)
    {
        lock (_probes)
        {
            _probes[id] = (probe, seams.Clock.GetUtcNow());
        }
    }

    private void StoreModels(string id, ModelList list)
    {
        lock (_probes)
        {
            _models[id] = list;
        }
    }

    // every probe on its own thread: the slowest one sets the wait, not their sum
    private static void RunAll(List<Action> work)
    {
        if (work.Count == 0)
        {
            return;
        }

        var tasks = work.Select(w => Task.Factory.StartNew(w, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();
        Task.WaitAll(tasks);
    }

    // one probe: its output, or why it failed (did not start, did not answer in time, a non-zero exit)
    private (string Output, string? Error) Call(IReadOnlyList<string> cmd, string shown)
    {
        try
        {
            var r = seams.Run(cmd, null, ProbeTimeout, null);
            if (r.ExitCode == 0)
            {
                return (r.Stdout, null);
            }

            var text = FirstLine(r.Stderr.Trim().Length > 0 ? r.Stderr : r.Stdout);
            return (string.Empty, $"{shown}: exit {r.ExitCode}" + (text.Length > 0 ? ": " + text : string.Empty));
        }
        catch (RunTimeoutException)
        {
            return (string.Empty, L($"{shown} не ответил за {ProbeTimeout} с. Проверьте, что он запускается из терминала, и нажмите «Повторить».",
                $"{shown} did not answer in {ProbeTimeout} s. Check that it starts from a terminal and press “Retry”."));
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException
            or UnauthorizedAccessException or AiflowError)
        {
            return (string.Empty, L($"{shown} не запустился: {e.Message}", $"{shown} did not start: {e.Message}"));
        }
    }

    private ModelList Models(IReadOnlyList<string> cmd, string? toolId = null)
    {
        var (output, error) = Call(cmd, string.Join(' ', cmd.Skip(1).Prepend(Path.GetFileNameWithoutExtension(cmd[0]))));
        var at = Time.Iso(seams.Clock);
        if (error is not null)
        {
            return new ModelList([], at, error);
        }

        return new ModelList(ParseModels(output, toolId), at, null);
    }

    /// <summary>Parses the stdout of a CLI's models command into deduplicated model ids.</summary>
    public static List<string> ParseModels(string output, string? toolId = null) =>
        output.Split('\n').Select(l => l.Trim())
            .Where(l => l.Length is > 0 and <= 200 && !l.Any(char.IsWhiteSpace))
            .Distinct(StringComparer.Ordinal).Take(MaxModels).ToList();

    private JsonObject Item(CliDescriptor desc, JsonObject config)
    {
        var probe = _probes[desc.CliId].Probe;
        var found = probe.Path is not null;
        var enabled = CliToolConfig.Enabled(config, desc.CliId) ?? (desc.DefaultOn && found);
        var state = !found ? CliStates.Missing
            : !enabled ? CliStates.Off
            : probe.Error is not null ? CliStates.Error
            : probe.SignedIn == false ? CliStates.Login
            : CliStates.Ok;
        var modelsFixed = desc.Capabilities.FixedModels.Count > 0;
        var models = modelsFixed
            ? new ModelList(desc.Capabilities.FixedModels, null, null)
            : _models.TryGetValue(desc.CliId, out var list) ? list : new ModelList([], null, null);
        JsonNode? plugin = null;
        if (found && _plugins.TryGetValue(desc.CliId, out var p) && p.Entry is { } entry)
        {
            plugin = new JsonObject { ["installed"] = entry.Installed, ["version"] = entry.Version, ["latest"] = entry.Latest };
        }

        JsonObject? modelLabels = null;
        lock (_probes)
        {
            if (_modelLabels.TryGetValue(desc.CliId, out var map) && map.Count > 0)
            {
                modelLabels = new JsonObject();
                foreach (var (k, v) in map)
                {
                    modelLabels[k] = v;
                }
            }
        }

        var harnessRows = new JsonArray([.. desc.Harnesses.Select(h =>
        {
            var obj = new JsonObject
            {
                ["id"] = h.Id,
                ["name"] = h.Name,
                ["plugin_install"] = h.PluginInstall,
                ["plugin_update"] = h.PluginUpdate,
                ["mcp_install"] = h.McpInstall,
            };
            if (h.InstallCommand is { Length: > 0 } cmd)
            {
                obj["install_command"] = cmd;
            }

            return (JsonNode?)obj;
        })]);

        return new JsonObject
        {
            ["id"] = desc.CliId,
            ["name"] = desc.Name,
            ["abbr"] = desc.Abbr,
            ["custom"] = false,
            ["enabled"] = enabled,
            ["state"] = state,
            ["why"] = Why(state),
            ["version"] = probe.Version,
            ["path"] = probe.Path,
            ["login"] = found ? (probe.SignedIn == true ? L("выполнен", "signed in") : probe.SignedIn == false ? L("нужен вход", "sign-in needed") : L("не проверяется", "not checked")) : null,
            ["login_raw"] = false,
            ["install"] = desc.InstallHint,
            ["install_hint"] = desc.InstallHint,
            ["session_hint"] = desc.SessionHint,
            ["error"] = probe.Error,
            ["models"] = new JsonArray([.. models.Items.Select(m => (JsonNode?)m)]),
            ["models_at"] = models.At,
            ["models_error"] = models.Error,
            ["models_fixed"] = modelsFixed,
            ["model_format"] = desc.Capabilities.ModelFormat,
            ["models_source"] = null,
            ["model_labels"] = modelLabels,
            ["plugin"] = plugin,
            ["plugin_id"] = desc.PluginId,
            ["plugin_installed"] = true,
            ["harnesses"] = harnessRows,
            ["efforts"] = desc.Capabilities.Efforts.Count > 0 ? new JsonArray([.. desc.Capabilities.Efforts.Select(e => (JsonNode?)e)]) : null,
            ["session"] = desc.Capabilities.Session,
            ["reviews"] = desc.Capabilities.Reviews,
            ["agents"] = AgentRefusals(desc.CliId),
            ["used_by"] = new JsonArray(),
        };
    }


    // why the CLI cannot run an agent of a plugin with this access; null: it can
    private static JsonObject AgentRefusals(string cli) => new()
    {
        [AgentAccess.Read] = AgentAccess.Refusal(cli, AgentAccess.Read),
        [AgentAccess.Write] = AgentAccess.Refusal(cli, AgentAccess.Write),
    };

    private JsonObject Item(CustomCli cli)
    {
        var probe = _probes[cli.Id].Probe;
        var models = cli.Models is null ? new ModelList([], null, null)
            : _models.TryGetValue(cli.Id, out var list) ? list : new ModelList([], null, null);
        var state = probe.Path is null ? CliStates.Missing : !cli.Enabled ? CliStates.Off : CliStates.Ok;
        return new JsonObject
        {
            ["id"] = cli.Id,
            ["name"] = cli.Name,
            ["abbr"] = Abbr(cli.Name),
            ["custom"] = true,
            ["enabled"] = cli.Enabled,
            ["state"] = state,
            ["why"] = Why(state),
            ["version"] = null,
            ["path"] = probe.Path,
            ["login"] = null,
            ["install"] = null,
            ["error"] = null,
            ["run"] = cli.Run,
            ["models_command"] = cli.Models,
            ["models"] = new JsonArray([.. models.Items.Select(m => (JsonNode?)m)]),
            ["models_at"] = models.At,
            ["models_error"] = models.Error,
            ["models_fixed"] = false,
            ["model_format"] = null,
            ["models_source"] = null,
            ["model_labels"] = null,
            ["login_raw"] = false,
            ["install_hint"] = null,
            ["session_hint"] = null,
            ["plugin"] = null,
            ["plugin_id"] = null,
            ["plugin_installed"] = true,
            ["harnesses"] = new JsonArray(),
            ["efforts"] = null,
            ["session"] = cli.Session,
            ["resume"] = cli.Resume,
            ["reviews"] = true,
            ["agents"] = AgentRefusals(cli.Id),
            ["used_by"] = new JsonArray(),
        };
    }

    /// <summary>The two letters of the icon of an added CLI: the first letters of two words, or the first two letters.</summary>
    public static string Abbr(string name)
    {
        var words = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var abbr = words.Length >= 2 ? $"{words[0][0]}{words[1][0]}" : name.Trim().Length >= 2 ? name.Trim()[..2] : name.Trim();
        return abbr.ToUpperInvariant();
    }

    /// <summary>The version in the output of a version probe: the first dotted number, else the first line (cut).</summary>
    public static string? VersionOf(string output)
    {
        var match = VersionRegex().Match(output);
        if (match.Success)
        {
            return match.Value;
        }

        var line = FirstLine(output);
        return line.Length == 0 ? null : line.Length > 40 ? line[..40] : line;
    }

    private static string FirstLine(string text)
    {
        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length > 300 ? line[..300] : line;
    }

    [GeneratedRegex(@"\d+(?:\.\d+)+(?:-[0-9A-Za-z.]+)?")]
    private static partial Regex VersionRegex();
}

/// <summary>The models of a CLI: the list, when it was read (null: a fixed list) and why there is none.</summary>
public sealed record ModelList(IReadOnlyList<string> Items, string? At, string? Error);
