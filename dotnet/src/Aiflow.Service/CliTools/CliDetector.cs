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

    /// <summary>The CLIs of the catalogue with an aiflow plugin, and the name of their harness.</summary>
    public static readonly IReadOnlyDictionary<string, string> PluginHarness = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [CliCatalog.Claude] = "claude-code",
        [CliCatalog.Codex] = CliCatalog.Codex,
        [CliCatalog.Qwen] = CliCatalog.Qwen,
        [CliCatalog.Opencode] = CliCatalog.Opencode,
        [CliCatalog.Antigravity] = CliCatalog.Antigravity,
    };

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
            var pluginIds = new HashSet<string>(pluginDescs.Select(d => d.CliId), StringComparer.Ordinal);

            var stale = new List<Action>();
            foreach (var desc in pluginDescs)
            {
                if (refresh || !_probes.TryGetValue(desc.CliId, out var p) || now - p.At >= CacheFor)
                {
                    _models.Remove(desc.CliId);
                    stale.Add(() => Keep(desc.CliId, ProbePlugin(desc)));
                }
            }

            foreach (var spec in CliCatalog.All)
            {
                if (pluginIds.Contains(spec.Id))
                {
                    continue;
                }

                if (refresh || !_probes.TryGetValue(spec.Id, out var p) || now - p.At >= CacheFor)
                {
                    _models.Remove(spec.Id);
                    stale.Add(() => Keep(spec.Id, Probe(spec)));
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

            foreach (var (id, name) in PluginHarness)
            {
                if (pluginIds.Contains(id))
                {
                    continue;
                }

                if (refresh || !_plugins.TryGetValue(id, out var plugin) || now - plugin.At >= CacheFor)
                {
                    stale.Add(() =>
                    {
                        var entry = Locate(CliCatalog.Find(id)!) is null ? null : harnesses.Get(name).InstalledPlugin();
                        lock (_probes)
                        {
                            _plugins[id] = (entry, seams.Clock.GetUtcNow());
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

            foreach (var spec in CliCatalog.All.Where(s => !pluginIds.Contains(s.Id) && Unlisted(s)))
            {
                lists.Add(() => ReadModels(spec));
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

            foreach (var spec in CliCatalog.All)
            {
                if (!pluginIds.Contains(spec.Id))
                {
                    items.Add(Item(spec, config, harnesses));
                }
            }

            foreach (var cli in customs)
            {
                items.Add(Item(cli));
            }

            return new JsonObject { ["tools"] = items, ["setup_done"] = GlobalSettings.ToolsSetupDone() };
        }
    }

    /// <summary>The row of <see cref="Tools"/> for any CLI id (plugin or built-in), or null when unknown.</summary>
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

        return CliCatalog.Find(id) is { } spec ? Row(spec, models) : null;
    }

    /// <summary>
    /// The row of <see cref="Tools"/> of one CLI of the catalogue (the chat of a session needs only its own). A kept
    /// detection younger than <see cref="CacheFor"/> is used as it is, else only this CLI is probed: what was found about
    /// the others, and its age, stays. <paramref name="models"/> false: its models are not asked for.
    /// </summary>
    public JsonObject Row(CliToolSpec spec, bool models)
    {
        var config = GlobalSettings.ReadTools();
        lock (_gate)
        {
            if (!_probes.TryGetValue(spec.Id, out var p) || seams.Clock.GetUtcNow() - p.At >= CacheFor)
            {
                _models.Remove(spec.Id);
                Keep(spec.Id, Probe(spec));
            }

            if (models && Unlisted(spec))
            {
                ReadModels(spec);
            }

            return Item(spec, config, new Harnesses(Harness()));
        }
    }

    /// <summary>
    /// The CLIs (enabled plugins and built-in catalogue) on which a session can start now: enabled, installed, signed in.
    /// </summary>
    public IReadOnlyList<(string Id, string Name)> ReadyTools()
    {
        var config = GlobalSettings.ReadTools();
        lock (_gate)
        {
            var now = seams.Clock.GetUtcNow();
            var plugins = CliRegistry.Current.Enabled.Where(d => d.Capabilities.Session).ToList();
            var pluginIds = new HashSet<string>(plugins.Select(d => d.CliId), StringComparer.Ordinal);
            var specs = CliCatalog.All.Where(s => s.Session && !pluginIds.Contains(s.Id)).ToList();

            var stale = new List<Action>();
            foreach (var d in plugins.Where(d => !_probes.TryGetValue(d.CliId, out var p) || now - p.At >= CacheFor))
            {
                _models.Remove(d.CliId);
                stale.Add(() => Keep(d.CliId, ProbePlugin(d)));
            }

            foreach (var s in specs.Where(s => !_probes.TryGetValue(s.Id, out var p) || now - p.At >= CacheFor))
            {
                _models.Remove(s.Id);
                stale.Add(() => Keep(s.Id, Probe(s)));
            }

            RunAll(stale);
            var harnesses = new Harnesses(Harness());
            var result = new List<(string Id, string Name)>();
            foreach (var d in plugins)
            {
                if (JsonRead.AsString(Item(d, config)["state"]) == CliStates.Ok)
                {
                    result.Add((d.CliId, d.Name));
                }
            }

            foreach (var s in specs)
            {
                if (JsonRead.AsString(Item(s, config, harnesses)["state"]) == CliStates.Ok)
                {
                    result.Add((s.Id, s.Name));
                }
            }

            return result;
        }
    }

    /// <summary>
    /// The CLIs of the catalogue on which a session can start now: enabled, installed, signed in. Only those with an old
    /// detection are probed, all at the same time; nothing asks for their models.
    /// </summary>
    public IReadOnlyList<CliToolSpec> Ready()
    {
        var config = GlobalSettings.ReadTools();
        lock (_gate)
        {
            var now = seams.Clock.GetUtcNow();
            var specs = CliCatalog.All.Where(s => s.Session).ToList();
            var stale = specs.Where(s => !_probes.TryGetValue(s.Id, out var p) || now - p.At >= CacheFor).ToList();
            stale.ForEach(s => _models.Remove(s.Id));
            RunAll([.. stale.Select(s => (Action)(() => Keep(s.Id, Probe(s))))]);
            var harnesses = new Harnesses(Harness());
            return [.. specs.Where(s => JsonRead.AsString(Item(s, config, harnesses)["state"]) == CliStates.Ok)];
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

    // the CLI was found, but its models were not asked for yet
    private bool Unlisted(CliToolSpec spec) =>
        spec.ModelsArgs is not null && !_models.ContainsKey(spec.Id) && _probes[spec.Id].Probe is { Path: not null, Error: null };

    private void ReadModels(CliToolSpec spec) => StoreModels(spec.Id, Models([_probes[spec.Id].Probe.Path!, .. spec.ModelsArgs!], spec.Id));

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
            var pluginIds = new HashSet<string>(pluginDescs.Select(d => d.CliId), StringComparer.Ordinal);
            var builtins = CliCatalog.All.Where(s => !pluginIds.Contains(s.Id)).ToList();
            var ids = pluginDescs.Select(d => d.CliId).Concat(builtins.Select(s => s.Id)).Concat(customs.Select(c => c.Id)).ToList();
            if (ids.Any(id => !_probes.ContainsKey(id)) || builtins.Any(Unlisted) || pluginDescs.Any(UnlistedPlugin))
            {
                return ([], true);
            }

            var now = seams.Clock.GetUtcNow();
            var harnesses = new Harnesses(Harness());
            var rows = pluginDescs.Select(d => Item(d, config))
                .Concat(builtins.Select(s => Item(s, config, harnesses)))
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

    /// <summary>The command that signs in to <paramref name="spec"/> in a terminal; null when it is not found.</summary>
    public IReadOnlyList<string>? LoginCommand(CliToolSpec spec) =>
        Locate(spec) is { } path ? [path, .. spec.LoginCommand] : null;

    // where a CLI of the catalogue is: OpenCode as aiflow runs it (the seam), the others on PATH
    private string? Locate(CliToolSpec spec) =>
        spec.Id == CliCatalog.Opencode ? seams.OpencodeExe() : spec.Exes.Select(seams.Which).FirstOrDefault(p => p is not null);

    private HarnessEnv Harness() => seams.PanelHarnessEnv with { Run = seams.Run, Which = seams.Which };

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

    /// <summary>The probe of one CLI of the catalogue: found, the version, then the login check.</summary>
    public CliProbe Probe(CliToolSpec spec)
    {
        if (Locate(spec) is not { } path)
        {
            return new CliProbe(null, null, null, null);
        }

        var exe = spec.Exes[0];
        var (version, error) = Call([path, .. spec.VersionArgs], $"{exe} {string.Join(' ', spec.VersionArgs)}");
        if (error is not null)
        {
            return new CliProbe(path, null, null, error);
        }

        bool? signedIn = null;
        if (spec.LoginArgs is { } login)
        {
            var (_, loginError) = Call([path, .. login], $"{exe} {string.Join(' ', login)}");
            signedIn = loginError is null;
        }

        // an older opencode has no --variant: its row then has no effort levels (the save check and the reviewer follow)
        var noEffort = false;
        if (spec.Id == CliCatalog.Opencode && spec.Efforts is not null)
        {
            var (help, helpError) = Call([path, "run", "--help"], $"{exe} run --help");
            noEffort = helpError is not null || !Opencode.HelpNamesVariant(help);
            Opencode.RememberVariant(path, !noEffort); // the reviewer of this process reads the same answer
        }

        return new CliProbe(path, VersionOf(version), signedIn, null, noEffort);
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

    /// <summary>
    /// Parses the stdout of a CLI's models command into deduplicated model ids. For Antigravity CLI, <c>agy models</c>
    /// prints <c>&lt;slug&gt;\t&lt;Display Name&gt;</c> with one line per effort variant (<c>gemini-4-neon-high</c>),
    /// whereas <c>agy acp</c> selects the base model id (<c>gemini-4-neon</c>) and sets <c>thought_level</c> separately.
    /// </summary>
    public static List<string> ParseModels(string output, string? toolId = null)
    {
        IEnumerable<string> lines = output.Split('\n').Select(l => l.Trim());
        if (toolId == CliCatalog.Antigravity)
        {
            lines = lines.Select(ParseAntigravityModel).Where(m => m.Length > 0);
        }

        return lines
            .Where(l => l.Length is > 0 and <= 200 && !l.Any(char.IsWhiteSpace))
            .Distinct(StringComparer.Ordinal).Take(MaxModels).ToList();
    }

    private static string ParseAntigravityModel(string line)
    {
        if (line.Length == 0)
        {
            return string.Empty;
        }

        var sep = line.IndexOf('\t');
        if (sep < 0)
        {
            sep = line.IndexOf("  ", StringComparison.Ordinal);
        }

        var slug = (sep >= 0 ? line[..sep] : line).Trim();
        if (slug.Length == 0 || slug.Any(char.IsWhiteSpace))
        {
            return string.Empty;
        }

        return AntigravityEffortSuffix().Replace(slug, string.Empty);
    }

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

    private JsonObject Item(CliToolSpec spec, JsonObject config, Harnesses? harnesses = null)
    {
        var probe = _probes[spec.Id].Probe;
        var found = probe.Path is not null;
        var enabled = CliToolConfig.IsEnabled(config, spec, found);
        var state = !found ? CliStates.Missing
            : !enabled ? CliStates.Off
            : probe.Error is not null ? CliStates.Error
            : probe.SignedIn == false ? CliStates.Login
            : CliStates.Ok;
        var modelsFixed = spec.ModelsArgs is null && spec.FixedModels.Count > 0;
        var models = spec.ModelsArgs is null ? new ModelList(spec.FixedModels, null, null)
            : _models.TryGetValue(spec.Id, out var list) ? list : new ModelList([], null, null);
        JsonNode? plugin = null;
        if (found && _plugins.TryGetValue(spec.Id, out var p) && p.Entry is { } entry)
        {
            plugin = new JsonObject { ["installed"] = entry.Installed, ["version"] = entry.Version, ["latest"] = entry.Latest };
        }

        var harnessRows = new JsonArray();
        if (PluginHarness.TryGetValue(spec.Id, out var hName) && (harnesses ?? new Harnesses(Harness())).All.FirstOrDefault(h => h.Name == hName) is { } h)
        {
            var hObj = new JsonObject
            {
                ["id"] = h.Name,
                ["name"] = h.Title,
                ["plugin_install"] = h.SupportsPluginInstall,
                ["plugin_update"] = h.SupportsPluginUpdate,
                ["mcp_install"] = h.SupportsMcpInstall,
            };
            if (spec.Id == CliCatalog.Claude)
            {
                hObj["install_command"] = "claude plugin install aiflow@aiflow-local";
            }

            harnessRows.Add(hObj);
        }

        var modelFormat = spec.Id == CliCatalog.Claude ? "alias" : spec.Id == CliCatalog.Opencode ? "provider/model" : null;
        JsonObject? modelLabels = spec.Id == CliCatalog.Claude
            ? new JsonObject { ["opus"] = "Opus", ["sonnet"] = "Sonnet", ["haiku"] = "Haiku", ["fable"] = "Fable" }
            : null;
        var install = spec.InstallFor(seams.Platform);

        return new JsonObject
        {
            ["id"] = spec.Id,
            ["name"] = spec.Name,
            ["abbr"] = spec.Abbr,
            ["custom"] = false,
            ["enabled"] = enabled,
            ["state"] = state,
            ["why"] = Why(state),
            ["version"] = probe.Version,
            ["path"] = probe.Path,
            ["login"] = found ? LoginText(spec, probe) : null,
            ["login_raw"] = spec.Id == CliCatalog.Opencode,
            ["install"] = install,
            ["install_hint"] = install,
            ["session_hint"] = SessionHintOf(spec.Id),
            ["error"] = probe.Error,
            ["models"] = new JsonArray([.. models.Items.Select(m => (JsonNode?)m)]),
            ["models_at"] = models.At,
            ["models_error"] = models.Error,
            ["models_fixed"] = modelsFixed,
            ["model_format"] = modelFormat,
            ["models_source"] = spec.Id == CliCatalog.Opencode ? "opencode" : null,
            ["model_labels"] = modelLabels,
            ["plugin"] = plugin,
            ["plugin_id"] = null,
            ["plugin_installed"] = true,
            ["harnesses"] = harnessRows,
            ["efforts"] = spec.Efforts is { } efforts && !probe.NoEffort ? new JsonArray([.. efforts.Select(e => (JsonNode?)e)]) : null,
            ["session"] = spec.Session,
            ["reviews"] = spec.Reviews,
            ["agents"] = AgentRefusals(spec.Id),
            ["used_by"] = new JsonArray(), // the panel fills it from the configs of the projects (ToolUsage)
        };
    }

    private static string? SessionHintOf(string id) => id switch
    {
        CliCatalog.Codex => L(
            "На Codex сессия спрашивает разрешение, только когда выходит из песочницы, и ждёт ответа человека. Защита поиска не работает; граница записи и команда тестов — только если Codex запускает хуки.",
            "On Codex the session asks for approval only to leave its sandbox, and waits for a human answer. The search guard does not work; the write fence and the test command only if Codex runs hooks."),
        CliCatalog.Qwen => L(
            "На Qwen Code сессия не спрашивает разрешений ни в одном режиме, песочницы записи нет: файлы вне задачи охраняет только хук границы записи. Защита поиска не работает.",
            "On Qwen Code the session never asks in any mode and there is no write sandbox: only the write fence hook guards files outside the task. The search guard does not work."),
        CliCatalog.Antigravity => L(
            "На Antigravity CLI в режимах auto и bypassPermissions сессия запускается с --dangerously-skip-permissions без запросов прав (в acceptEdits — с подтверждением команд); файлы вне задачи охраняет хук границы записи. Защита поиска не работает. Хуки aiflow пишутся в .agents/hooks.json рабочей копии и не попадают в коммиты.",
            "On Antigravity CLI, auto and bypassPermissions launch with --dangerously-skip-permissions without permission prompts (acceptEdits asks before running commands); the write fence hook guards files outside the task. The search guard does not work. The aiflow hooks go into .agents/hooks.json of the worktree and stay out of commits."),
        CliCatalog.Opencode => L(
            "На opencode сессия пишет в рабочей копии, папке задачи и подключённых папках без вопросов, другие папки закрыты (кроме bypassPermissions). Хуков aiflow нет: ни границы записи, ни защиты поиска; правка задачи приходит со следующим ходом.",
            "On opencode the session writes in the worktree, the job folder and the attached folders without asking; other folders are closed (except bypassPermissions). There are no aiflow hooks: no write fence, no search guard; an amendment comes with the next turn."),
        CliCatalog.Cursor => L(
            "На Cursor CLI правила разрешений сессии пишутся в .cursor/cli.json рабочей копии и не попадают в коммиты (если проект хранит этот файл в git, нужен режим bypassPermissions). Хуков aiflow нет; правка задачи приходит со следующим ходом. Токены Cursor не сообщает.",
            "On Cursor CLI the permission rules of the session go into .cursor/cli.json of the worktree and stay out of commits (if the project tracks that file, choose bypassPermissions). There are no aiflow hooks; an amendment comes with the next turn. Cursor reports no tokens."),
        _ => null,
    };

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

    // the login line: the check of the catalogue, the opencode Go key, or "not checked"
    private static string LoginText(CliToolSpec spec, CliProbe probe)
    {
        if (spec.Id == CliCatalog.Opencode)
        {
            return GlobalSettings.KeySet() ? L("ключ opencode Go", "opencode Go key") : L("без ключа opencode Go", "no opencode Go key");
        }

        return probe.SignedIn switch
        {
            true => L("выполнен", "signed in"),
            false => L("нужен вход", "sign-in needed"),
            null => L("не проверяется", "not checked"),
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

    [GeneratedRegex(@"-(?:low|medium|high|xhigh|max)$", RegexOptions.IgnoreCase)]
    private static partial Regex AntigravityEffortSuffix();
}

/// <summary>The models of a CLI: the list, when it was read (null: a fixed list) and why there is none.</summary>
public sealed record ModelList(IReadOnlyList<string> Items, string? At, string? Error);
